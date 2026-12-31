using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DrawSize = System.Drawing.Size;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static int passed;
        private static void Require(bool value, string message) { if (!value) throw new Exception(message); }
        private static void Test(string label, Action action) { action(); passed++; Console.WriteLine("PASS  " + label); }
        private static void Reject(Action action)
        {
            try { action(); } catch { return; } throw new Exception("Expected rejection.");
        }
        private static void Until(Func<bool> condition, string message)
        {
            if (!SpinWait.SpinUntil(condition, 6500)) throw new TimeoutException(message);
        }
        private static byte[] Random(int n) { var b = new byte[n]; using (var r = RandomNumberGenerator.Create()) r.GetBytes(b); return b; }
        [STAThread]
        internal static int Main(string[] args)
        {
            AppDomain.CurrentDomain.UnhandledException += (s,e) => {
                var ex = e.ExceptionObject as Exception;
                if (ex != null) { Console.Error.WriteLine("Unhandled " + ex.GetType().FullName + " | " + ex.Message); Console.Error.WriteLine(ex.StackTrace); }
            };
            string root = Path.GetFullPath(Path.GetTempPath());
            string directory = Path.Combine(root, "DirectDesk-Checks-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                if(args.Contains("--interaction-only"))
                {
                    Test("recents and cross-network history",()=>RecentConnectionsStoreCheck(directory));
                    Test("cursor feedback before activation, custom shapes and collaboration",CursorFramesCheck);
                    var app=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
                    Ui.InstallTheme();
                    Test("native quality, relay limits, password visibility and authenticated history",()=>NativeViewerSettingsCheck(directory));
                    Test("inactive dual-window hover and focus boundaries",()=>ViewerDisplaysUiCheck(directory));
                    Test("recent picker, reauthentication and certificate continuity",()=>RecentConnectionsWindowCheck(directory));
                    Test("single member and local clipboard guards",TextCopyGuardsCheck);
                    Test("single controller text copy via keyboard and context menu",()=>TextCopyWindowCheck(directory));
                    Test("delayed clipboard events, competing changes and disconnect",DelayedClipboardCheck);
                    Test("independent clipboard gestures from two controllers",()=>MemberCopyCheck(directory));
                    app.Shutdown(); return 0;
                }
                if(args.Contains("--transfer-ui-only"))
                {
                    var app=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
                    Ui.InstallTheme();
                    Test("clipboard file progress, queued cancellation and retry",()=>FileClipboardWindowCheck(directory));
                    Test("file upload/download progress and retry",()=>FileBatchCheck(directory));
                    Test("local import progress, cancellation, collision and empty files",()=>ImportProgressCheck(directory));
                    app.Shutdown(); return 0;
                }
                if(args.Contains("--member-copy-only"))
                {
                    Test("delayed clipboard events, competing changes and disconnect",DelayedClipboardCheck);
                    Test("independent clipboard gestures from two controllers",()=>MemberCopyCheck(directory));
                    return 0;
                }
                if(args.Length==2 && args[0]=="--pointer-window")
                {
                    Test("installed mouse input in a dedicated blank Windows window",()=>NativePointerWindowCheck(directory,args[1]));
                    return 0;
                }
                if(args.Length==1 && args[0]=="--pointer-only")
                {
                    Test("pointer refusal, gesture ownership, coordinate precision and live video recovery",()=>PointerRecoveryCheck(directory));
                    return 0;
                }
                if(args.Length==1 && args[0]=="--displays-only")
                {
                    Test("approved physical display geometry, gaps, input and topology changes",DesktopLayoutCheck);
                    Test("negotiated displays, live scope changes and compatible single-screen peers",()=>MonitorProtocolCheck(directory));
                    var app=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown }; Ui.InstallTheme();
                    Test("top-edge pixels, toolbar hit testing and wrapping at three render scales",ViewerChromeCheck);
                    Test("interactive split display windows, live crops and read-only scope",()=>ViewerDisplaysUiCheck(directory));
                    app.Shutdown(); return 0;
                }
                if(args.Length==1 && args[0]=="--audio-only")
                {
                    Test("Windows audio format, bounded queue and bridge validation",WindowsAudioCheck);
                    Test("authenticated foreground stereo and application microphone routing",()=>AudioSessionCheck(directory));
                    var app=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown }; Ui.InstallTheme();
                    Test("WPF audio meters, focus, microphone opt-in and output selection",()=>AudioWindowControlsCheck(directory));
                    app.Shutdown();
                    return 0;
                }
                if(args.Length==1 && args[0]=="--keyboard-foreground")
                {
                    Test("foreground Windows shortcuts and local keyboard release",()=>ViewerForegroundKeyboardCheck(directory)); return 0;
                }
                if(args.Length==2 && args[0]=="--interaction-windows")
                {
                    Environment.SetEnvironmentVariable("DIRECTDESK_TEST_INTERACTION_WINDOWS",Directory.CreateDirectory(args[1]).FullName);
                    Test("recent picker and hover in an isolated Windows window station",()=>ShellClipboardIsolatedCheck(directory)); return 0;
                }
                if(args.Length==1 && args[0]=="--shell-clipboard-only")
                {
                    Test("isolated native Windows Shell clipboard paste",()=>ShellClipboardIsolatedCheck(directory)); return 0;
                }
                if(args.Length==1 && args[0]=="--file-clipboard-only")
                {
                    var app=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown }; Ui.InstallTheme();
                    Test("gesture-scoped Explorer file clipboard and TLS media paste",()=>FileClipboardWindowCheck(directory));
                    Test("local selection handles, identities and authenticated clipboard downloads",()=>HostClipboardFileCheck(directory));
                    app.Shutdown(); return 0;
                }
                if(args.Length==1 && args[0]=="--company-update")
                {
                    Test("company release, signed download, activation and portable relaunch target",()=>CompanyUpdateCheck(directory));
                    return 0;
                }
                if(args.Length==1 && args[0]=="--native-performance-only")
                {
                    RunNativeRustDeskPerformanceChecks(); return 0;
                }
                if (args.Length == 1 && args[0] == "--github-account-only")
                {
                    Test("exact GitHub authorization page and rejection of unsafe browser targets",GitHubAuthorizationUriCheck);
                    var app = new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
                    var controller = new MainController(directory); app.MainWindow = controller.Window;
                    try { Test("GitHub account row and initial login action",()=>GitHubAccountRowCheck(controller.Window)); }
                    finally { controller.Window.Close(); app.Shutdown(); }
                    return 0;
                }
                if (args.Length == 2 && (args[0] == "--layout" || args[0] == "--device-layout" || args[0] == "--recent-layout" || args[0] == "--members-layout"))
                {
                    Test("WPF windows, navigation and layout", () => Layout(args,directory,false)); return 0;
                }
                if (args.Length == 2 && args[0] == "--qr-fixture")
                {
                    var app = new Application(); Ui.InstallTheme();
                    var sample = new Link(IPAddress.Parse("192.0.2.1"),Link.DefaultPort,new byte[32],new byte[32]);
                    File.WriteAllBytes(args[1],WorkbenchDialogs.QrBytes(sample.Encode())); app.Shutdown(); return 0;
                }
                if (args.Length == 1 && args[0] == "--members-only")
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown }; Ui.InstallTheme();
                    Test("mixed desktop, explicit collaboration and gesture ownership",()=>MixedCollaborationCheck(directory));
                    Test("independent simultaneous approvals and four reserved seats",()=>PendingSeatsCheck(directory));
                    Test("live collaboration switch in the workbench",()=>LiveCollaborationUiCheck(directory));
                    Test("keyboard focus, shortcut routing and key releases",ViewerKeyboardCheck);
                    Test("host member controls, isolated files and four collaborating clients",() => HostMemberCheck(directory));
                    app.Shutdown(); return 0;
                }
                if (args.Length == 1 && args[0] == "--workbench-only")
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    var controller = new MainController(directory); app.MainWindow = controller.Window;
                    Test("workbench through WPF",() => WorkbenchWindowCheck(controller,directory)); controller.Window.Close(); return 0;
                }
                Test("invite, host identity, protected storage and saved devices", () => IdentityCheck(directory));
                Test("saved endpoints keep aliases and pinned identities across updates and stale writers",() => SavedEndpointCheck(Path.Combine(directory,"endpoint-book")));
                Test("private recent connections, deduplication and limits",() => RecentConnectionsStoreCheck(directory));
                Test("delta capture, stationary frame suppression and JPEG composition", FramesCheck);
                Test("pixel-tight caret and edge updates, reserved channel and legacy decoder",SmallDamageCheck);
                Test("scroll copy integrity, lossless text and identical-input byte comparison", OfficeFramesCheck);
                Test("display fit, pointer mapping, bounds and filename validation", Geometry);
                Test("approved physical display geometry, gaps, input and topology changes",DesktopLayoutCheck);
                Test("negotiated displays, live scope changes and compatible single-screen peers",()=>MonitorProtocolCheck(directory));
                Test("TLS loopback, input, monitor switch, profiles, clipboard and file round trip", () => SessionCheck(directory, true));
                Test("view-only enforcement, reconnect, bad pin, bad token and busy host", () => SessionCheck(directory, false));
                Test("temporary invitations expire across share restarts", () => TemporaryCodes(directory));
                Test("address pairing, certificate proof, password rotation and scoped reconnect", () => AddressPairingCheck(directory));
                Test("short device codes, typo validation and compatibility with direct invitations",DeviceCodeCheck);
                Test("RustDesk receiver IPC frame boundaries, short reads and length caps",RustDeskReceiverFramesCheck);
                RunNativeRustDeskPerformanceChecks();
                Test("case-sensitive alphanumeric invitations, legacy decoding, expiry and guessing limits",QuickRulesCheck);
                Test("manual password, pinned TLS, one-use admission, rotation and trusted devices",()=>ManualPairCheck(directory));
                Test("Windows audio format, bounded queue and bridge validation",WindowsAudioCheck);
                Test("authenticated foreground stereo and application microphone routing",()=>AudioSessionCheck(directory));
                Test("signed update, cancellation, package integrity, repair and portable launch selection",()=>SignedUpdateCheck(directory));
                Test("HTTPS update address, GitHub asset redirects and manifest limits",()=>InternetUpdateCheck(directory));
                Test("exact GitHub authorization page and rejection of unsafe browser targets",GitHubAuthorizationUriCheck);
                Test("clipboard change routing, private formats and newer local copies",TextCopyGuardsCheck);
                Test("local paste permissions, invitation exclusion, origin and shortcut routing",PasteBoundaryCheck);
                Test("delayed clipboard events, competing changes and disconnect",DelayedClipboardCheck);
                Test("independent clipboard gestures from two controllers",()=>MemberCopyCheck(directory));
                Test("local selection handles, identities and authenticated clipboard downloads",()=>HostClipboardFileCheck(directory));
                Test("temporary and saved custom modes across restarts, with a 1.6.0 password fixture",()=>PasswordModesAcrossStarts(directory));
                Test("cursor deltas, moving windows and native overlay clipping",CursorFramesCheck);
                Test("pointer refusal, gesture ownership, coordinate precision and live video recovery",()=>PointerRecoveryCheck(directory));
                Test("separate cursor via TLS, latest input, collaboration movement and legacy fallback",()=>CursorSessionCheck(directory));
                Test("separate file, viewing, wall and simultaneous collaboration sessions", () => ModeCheck(directory));
                Test("negotiated clipboard and files, explicit transfers and host opt-outs",()=>TeamExchangeCheck(directory));
                Test("1.5 cooperation with files, lower scopes and explicit host denial",()=>OldCollaborationCheck(directory));
                Test("device signature bound to host and fresh challenge", () => ProofCheck(directory));
                Test("persistent trust, independent device keys, scoped permissions and live revocation", () => TrustCheck(directory));
                Test("pending approval times out and stop cancels admission", () => PendingCheck(directory));
                Test("WPF navigation, live viewer rendering and file-window listing", () => Layout(args,directory));
                if (!args.Contains("--fixtures-only") && Native.InteractiveDesktop())
                    Test("native desktop capture and decode in memory", () => {
                        var d = new Display(System.Windows.Forms.Screen.PrimaryScreen);
                        using (var f = d.Create(Quality.All[1]))
                        {
                            var presenter = new FramePresenter(); presenter.Apply(f.Next(1));
                            Require(presenter.Bitmap.PixelWidth == Quality.All[1].SizeFor(d.Bounds.Size).Width, "desktop capture dimensions");
                        }
                    });
                else Console.WriteLine("SKIP  native screen capture (fixture-only run or no unlocked desktop)");
                Console.WriteLine("Completed " + passed + " verification groups."); return 0;
            }
            catch (Exception e)
            {
                for (var current = e; current != null; current = current.InnerException)
                { Console.Error.WriteLine(current.GetType().FullName); Console.Error.WriteLine(current.Message); Console.Error.WriteLine(current.StackTrace); }
                return 1;
            }
            finally
            {
                if (Path.GetDirectoryName(Path.GetFullPath(directory)).TrimEnd('\\') == root.TrimEnd('\\') &&
                    Path.GetFileName(directory).StartsWith("DirectDesk-Checks-", StringComparison.Ordinal) && Directory.Exists(directory))
                    Directory.Delete(directory,true);
            }
        }
        private static void IdentityCheck(string dir)
        {
            Link code;
            using (var id = Vault.GetIdentity(dir,false)) code = id.Invite(IPAddress.Loopback, Link.DefaultPort);
            var decoded = Link.Parse(code.Encode());
            Require(decoded.Address.Equals(code.Address) && decoded.Port == code.Port && Link.Matches(decoded.Token,code.Token), "invitation round-trip");
            Reject(() => Link.Parse("DD1-x")); Reject(() => Link.Parse(code.Encode().Substring(1)));
            using (var id = Vault.GetIdentity(dir,false))
                Require(id.Invite(IPAddress.Loopback, Link.DefaultPort).Encode() == code.Encode(), "identity restored");
            string oldFile = Path.Combine(dir,"devices.bin");
            Vault.Write(oldFile,Packet.Make(w => { w.Write(1); w.Write("Lab"); w.Write(code.Encode()); }));
            var favorites = new SavedDevices(dir); favorites.Load();
            Require(favorites.Items.Single().Code == code.Encode(),"old address book without aliases");
            Vault.Write(oldFile,Packet.Make(w => { w.Write(1); w.Write("Lab"); w.Write(code.Encode()); w.Write((byte)1); w.Write("旧备注"); }));
            favorites.UpdateConnected("Lab 2",code);
            var restored = new SavedDevices(dir); restored.Load();
            Require(restored.Items.Count == 1 && restored.Items[0].Name == "Lab 2" && restored.Items[0].Code == code.Encode() && restored.Items[0].Alias == "旧备注","migrated favorite and alias");
            Require(!Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(dir,"devices-v2.bin"))).Contains(code.Encode()), "code stored in clear");
            restored.Forget(restored.Items[0]); favorites.Load(); Require(favorites.Items.Count == 0, "forget");
            using (var id = Vault.GetIdentity(dir,true))
                Require(!Link.Matches(id.Token,code.Token) && !Link.Matches(id.Invite(code.Address,code.Port).Fingerprint,code.Fingerprint), "rotation");
        }
        private static void Paint(Dib target, int state)
        {
            using (var view = target.View(new Rectangle(0,0,target.Width,target.Height)))
            using (var g = Graphics.FromImage(view))
            {
                g.Clear(Color.FromArgb(29,55,66));
                if (state > 0) g.FillRectangle(Brushes.Crimson,17,11,30,28);
                if (state > 1) g.FillRectangle(Brushes.Gold,target.Width-19,target.Height-18,15,14);
            }
        }
        private static byte[] Pixel(FramePresenter p, int x, int y)
        {
            var sample = new byte[4]; p.Bitmap.CopyPixels(new Int32Rect(x,y,1,1),sample,4,0); return sample;
        }
        private static void FramesCheck()
        {
            var p = new FramePresenter(); int state = 0;
            using (var f = new FrameEncoder(new DrawSize(643,365), 90, dib => Paint(dib,state)))
            {
                byte[] full = f.Next(1); p.Apply(full);
                Require(f.Next(2) == null,"idle frame");
                byte[] old = Pixel(p,31,20); state = 1; byte[] delta = f.Next(2);
                Require(delta.Length < full.Length,"dirty region not reduced"); p.Apply(delta);
                Require(Pixel(p,31,20)[2] > old[2]+100, "patch pixel incorrect");
                state = 2; p.Apply(f.Next(3));
                Require(Pixel(p,632,354)[2] > 190 && Pixel(p,31,20)[2] > 170,"far corner patch");
                Require(f.Next(4) == null,"static final frame");
                Reject(() => p.Apply(full.Take(20).ToArray()));
            }
        }
        private static void Geometry()
        {
            Require(Marshal.SizeOf(typeof(Native.Input)) == 40 && Marshal.OffsetOf(typeof(Native.Input),"Data").ToInt32() == 8, "Win64 SendInput layout");
            ushort x,y;
            Require(!ViewerWindow.MapPoint(new System.Windows.Point(10,5),100,100,200,100,false,out x,out y),"letterbox input");
            Require(ViewerWindow.MapPoint(new System.Windows.Point(99.9,74.9),100,100,200,100,false,out x,out y) && x == 65535 && y == 65535,"last pixel");
            Require(ViewerWindow.MapPoint(new System.Windows.Point(-20,120),100,100,200,100,true,out x,out y) && x == 0 && y == 65535,"drag clamp");
            var ultra = Quality.All[2].SizeFor(new DrawSize(7680,4320)); Require(ultra.Width <= 4096 && (long)ultra.Width*ultra.Height <= 8388608,"pixel budget");
            foreach (string s in new[] { "../a", @"..\a", @"C:\a", "a:b", "CON.txt", ".directdesk.part", "a.", "file\u202Etxt" })
                Reject(() => FileExchange.CleanName(s));
            Require(FileExchange.CleanName("样片 01.mov") == "样片 01.mov","valid name");
        }
        private static void TemporaryCodes(string directory)
        {
            var desktop = new[] { new HostSource { Name = "Fixture", Available = () => true, Input = () => new ProbeInput(),
                Frames = q => new FrameEncoder(new DrawSize(127,71),q.Jpeg,d => Paint(d,0)) } };
            var options = new ExchangeOptions(); Link previous; int port;
            using (var first = new HostService(Vault.GetIdentity(directory,false),IPAddress.Loopback,0,desktop,false,options,true,new TrustedDevices(directory),AllowOnce))
            {
                previous = first.Invitation; port = previous.Port;
                using (var client = new ViewerConnection(directory)) client.Open(previous,1);
            }
            using (var next = new HostService(Vault.GetIdentity(directory,false),IPAddress.Loopback,port,desktop,false,options,true,new TrustedDevices(directory),AllowOnce))
            {
                Require(Link.Matches(next.Invitation.Fingerprint,previous.Fingerprint) && !Link.Matches(next.Invitation.Token,previous.Token),"temporary credentials");
                Reject(() => { using (var c = new ViewerConnection(directory)) c.Open(previous,1); });
                using (var c = new ViewerConnection(directory)) c.Open(next.Invitation,1);
            }
        }
        private static void AllowOnce(ConnectionRequest request) { request.Reply(AccessDecision.AllowOnce); }
        private static void ProofCheck(string dir)
        {
            byte[] host = Random(32), challenge = Random(32); TrustedDevice device;
            byte[] signed = DeviceProof.Create(dir,host,challenge,out device);
            Require(DeviceProof.Verify(host,challenge,signed).Id == device.Id,"valid device signature");
            Reject(() => DeviceProof.Verify(host,Random(32),signed));
            Reject(() => DeviceProof.Verify(Random(32),challenge,signed));
        }
        private static HostSource[] TestSource()
        {
            return new[] { new HostSource { Name = "Fixture", Available = () => true, Input = () => new ProbeInput(),
                Frames = q => new FrameEncoder(new DrawSize(127,71),q.Jpeg,d => Paint(d,0)) } };
        }
        private static void Visit(HostService host, Link link, string directory)
        {
            using (var viewer = new ViewerConnection(directory)) viewer.Open(link,0);
            Until(() => host.Peer == null,"desktop slot retained");
        }
        private static void TrustCheck(string root)
        {
            string dir = Path.Combine(root,"trust-host"), first = Path.Combine(root,"viewer-a"), second = Path.Combine(root,"viewer-b");
            var store = new TrustedDevices(dir); AccessDecision answer = AccessDecision.Deny; int prompts = 0;
            Action<ConnectionRequest> confirm = request => { Interlocked.Increment(ref prompts); request.Reply(answer); };
            var source = TestSource(); var exchange = new ExchangeOptions { Directory = Path.Combine(dir,"exchange") };
            Link saved;
            using (var host = new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,source,false,exchange,true,store,confirm))
            {
                saved = host.Invitation;
                Reject(() => Visit(host,saved,first));
                Require(prompts == 1 && store.List().Count == 0,"denial persisted a device");
                answer = AccessDecision.AllowOnce; Visit(host,saved,first); Visit(host,saved,first);
                Require(prompts == 3 && store.List().Count == 0,"one visit conferred persistent access");
                answer = AccessDecision.TrustDevice; Visit(host,saved,first);
                Require(prompts == 4 && store.List().Count == 1,"trusted enrollment");
            }
            using (var host = new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,saved.Port,source,false,exchange,true,new TrustedDevices(dir),confirm))
            {
                answer = AccessDecision.Deny; Visit(host,saved,first);
                using (var remembered = new ViewerConnection(first))
                {
                    var bookmark = saved.Bookmark();
                    Require(bookmark.Token.All(b => b == 0),"trusted bookmark contains pairing secret");
                    remembered.Open(bookmark,0); Require(remembered.Paired,"trusted bookmark did not verify device");
                }
                Until(() => host.Peer == null,"bookmark did not disconnect");
                Require(prompts == 4 && !Link.Matches(host.Invitation.Token,saved.Token),"trusted reconnect with rotated invitation");
                Reject(() => Visit(host,saved,second)); Require(prompts == 4,"expired code reached approval");
                Reject(() => Visit(host,host.Invitation,second)); Require(prompts == 5,"another key on same IP and computer name inherited trust");
            }
            using (var host = new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,saved.Port,source,true,exchange,true,store,confirm))
            {
                Reject(() => Visit(host,saved,first)); Require(prompts == 6,"expanded grant bypassed confirmation");
                answer = AccessDecision.AllowOnce; Visit(host,saved,first);
                Require(store.List().Single().Access == ShareAccess.View,"one-time escalation widened trust");
                answer = AccessDecision.TrustDevice;
                using (var viewer = new ViewerConnection(first))
                {
                    viewer.Open(saved,0);
                    using (var rx = new Receiver(viewer))
                    {
                        Until(() => rx.Width == 127,"trusted viewer did not render");
                        var device = store.List().Single();
                        Require((device.Access & ShareAccess.Files) != 0,"expanded grant not saved");
                        using (var files = new FileClient(saved,viewer.Ticket)) files.List();
                        host.Revoke(device);
                        Require(rx.Thread.Join(5000) && store.List().Count == 0,"revoke did not end active trust");
                        Reject(() => { using (var files = new FileClient(saved,viewer.Ticket)) files.List(); });
                    }
                }
                answer = AccessDecision.Deny; int count = prompts;
                Reject(() => Visit(host,saved,first)); Require(prompts == count,"revoked key accepted expired invitation");
                Reject(() => Visit(host,host.Invitation,first)); Require(prompts == count+1,"revoked device skipped approval");
            }
        }
        private static void PendingCheck(string root)
        {
            string dir = Path.Combine(root,"pending"); var store = new TrustedDevices(dir);
            ConnectionRequest pending = null;
            using (var host = new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,TestSource(),false,new ExchangeOptions(),true,store,
                request => Volatile.Write(ref pending,request)))
            {
                var timer = Stopwatch.StartNew(); var attempt = Task.Run(() => Reject(() => Visit(host,host.Invitation,dir)));
                Until(() => Volatile.Read(ref pending) != null,"no local approval");
                Require(host.Peer == null && store.List().Count == 0,"pending request acquired desktop");
                Require(attempt.Wait(35000) && timer.ElapsedMilliseconds >= ConnectionRequest.TimeoutSeconds * 1000,"consent timeout");
                pending.Reply(AccessDecision.TrustDevice);
                Require(pending.Decision.Result == AccessDecision.Deny && store.List().Count == 0,"late grant");
                Volatile.Write(ref pending,null); attempt = Task.Run(() => Reject(() => Visit(host,host.Invitation,dir)));
                Until(() => Volatile.Read(ref pending) != null,"no second approval");
                host.Dispose(); pending.Reply(AccessDecision.TrustDevice);
                Require(attempt.Wait(5000) && pending.Decision.Result == AccessDecision.Deny && store.List().Count == 0,"stopped host accepted pending approval");
            }
        }
        private sealed class ProbeInput : IRemoteInput
        {
            internal int Calls, Released;
            internal volatile string Typed;
            public bool Pointer(PointerAction a,ushort x,ushort y,int wheel) { Interlocked.Increment(ref Calls); return true; }
            public void Key(byte k,bool d,bool ex) { Interlocked.Increment(ref Calls); }
            public void Text(string s) { Typed=s; Interlocked.Increment(ref Calls); }
            public void Release() { Interlocked.Increment(ref Released); }
        }
        private sealed class Receiver : IDisposable
        {
            private readonly ViewerConnection connection;
            internal readonly Thread Thread;
            internal volatile int Width;
            internal Exception Error;
            internal Receiver(ViewerConnection value)
            {
                connection = value;
                Thread = new Thread(() => {
                    try
                    {
                        var presenter = new FramePresenter();
                        connection.Receive(b => { presenter.Apply(b,connection.EnhancedFrames); Width = presenter.Bitmap.PixelWidth; });
                    }
                    catch (Exception e) { Error = e; }
                }) { IsBackground=true };
                Thread.SetApartmentState(ApartmentState.STA); Thread.Start();
            }
            public void Dispose() { connection.Dispose(); Require(Thread.Join(5000),"receiver did not stop"); }
        }
        private static void SessionCheck(string dir, bool control)
        {
            var input = new ProbeInput(); int encoders = 0;
            string clipboard = "初始"; string received = null;
            var options = new ExchangeOptions { Directory = Path.Combine(dir,"exchange"),
                ReadClipboard = () => Volatile.Read(ref clipboard), WriteClipboard = s => Volatile.Write(ref clipboard,s) };
            var sources = new[] { 331, 423 }.Select(width => new HostSource {
                Name = "Test " + width, Available = () => true, Input = () => input,
                Frames = quality => { Interlocked.Increment(ref encoders); return new FrameEncoder(new DrawSize(width,171),quality.Jpeg,dib => Paint(dib,1)); }
            }).ToArray();
            using (var host = new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,sources,control,options,false,new TrustedDevices(dir),AllowOnce))
            {
                Link link = host.Invitation;
                if (!control)
                {
                    var otherPin = new Link(link.Address,link.Port,Random(32),link.Token);
                    var otherToken = new Link(link.Address,link.Port,link.Fingerprint,Random(32));
                    Reject(() => { using (var c = new ViewerConnection(dir)) c.Open(otherPin,1); });
                    Reject(() => { using (var c = new ViewerConnection(dir)) c.Open(otherToken,1); });
                }
                using (var c = new ViewerConnection(dir))
                {
                    c.Open(link,1);
                    Require(c.CanControl == control && c.CanClipboard == control && c.CanFiles == control, "negotiated permissions");
                    Require(c.Monitors.Length == 2,"monitor list");
                    c.ClipboardReceived = s => Volatile.Write(ref received,s);
                    using (var rx = new Receiver(c))
                    {
                        Until(() => rx.Width == 331 && Interlocked.Read(ref c.Latency) >= 0, "first frame and RTT");
                        Reject(() => { using (var busy = new ViewerConnection(dir)) busy.Open(link,1); });
                        c.Queue(Kind.Key,new byte[]{65,1,0}); c.Queue(Kind.Key,new byte[]{65,0,0});
                        c.Queue(Kind.Pointer,new byte[9]); c.Queue(Kind.Text,Encoding.UTF8.GetBytes("你好，Desktop"));
                        c.Queue(Kind.ClipPut,Encoding.UTF8.GetBytes("互传文本")); c.Queue(Kind.ClipGet,new byte[0]);
                        c.Queue(Kind.Monitor,new byte[]{1});
                        Until(() => rx.Width == 423, "monitor did not switch");
                        int count = Volatile.Read(ref encoders);
                        c.Queue(Kind.Profile,new byte[]{0}); Until(() => Volatile.Read(ref encoders) > count,"quality switch");
                        if (control)
                        {
                            Until(() => Volatile.Read(ref received) == "互传文本", "clipboard round trip");
                            Require(input.Calls == 4 && input.Typed == "你好，Desktop" && input.Released > 0, "input mapping or release");
                            FilesCheck(dir,options.Directory,link,c.Ticket);
                        }
                        else
                        {
                            Require(input.Calls == 0 && Volatile.Read(ref clipboard) == "初始" && received == null,"view-only modified state");
                            Reject(() => { using (var fc=new FileClient(link,c.Ticket)) fc.List(); });
                        }
                        Require(rx.Error == null,"unexpected read failure: " + rx.Error);
                    }
                    Until(() => host.Peer == null,"active slot did not release");
                }
                using (var reconnect = new ViewerConnection(dir))
                {
                    reconnect.Open(link,1);
                    using (var rx = new Receiver(reconnect))
                    {
                        Until(() => rx.Width == 331,"reconnect did not produce a frame");
                        host.Dispose(); Require(rx.Thread.Join(5000),"stop sharing did not disconnect viewer");
                    }
                }
            }
        }
        private static void FilesCheck(string dir,string exchange,Link link,byte[] ticket)
        {
            byte[] data = Random(1357911); string name = "互传校验.bin";
            string source = Path.Combine(dir,name), target = Path.Combine(dir,"download.bin");
            File.WriteAllBytes(source,data);
            using (var fc = new FileClient(link,ticket)) Require(fc.Upload(source,null)==name,"upload name");
            using (var fc = new FileClient(link,ticket)) Require(fc.Upload(source,null)!=name,"collision overwrote existing file");
            using (var fc = new FileClient(link,ticket))
                Require(fc.List().Any(f => f.Name == name && f.Length == data.Length),"file list");
            using (var fc = new FileClient(link,ticket)) fc.Download(name,target,null);
            Require(data.SequenceEqual(File.ReadAllBytes(target)) && data.SequenceEqual(File.ReadAllBytes(Path.Combine(exchange,name))),"payload mismatch");
            string empty = Path.Combine(dir,"empty.dat"); File.WriteAllBytes(empty,new byte[0]);
            using (var fc = new FileClient(link,ticket)) fc.Upload(empty,null);
            using (var fc = new FileClient(link,ticket)) fc.Download("empty.dat",target,null,true);
            Require(new FileInfo(target).Length==0,"empty file");
            Reject(() => { using (var fc=new FileClient(link,ticket)) fc.Download(name,target,null); });
            Require(new FileInfo(target).Length==0,"unapproved local overwrite");
            Reject(() => { using (var fc = new FileClient(link,Random(32))) fc.List(); });
            using (var tcp = new TcpClient())
            using (var ssl = Transport.Connect(tcp,link))
            {
                var wire = new Wire(ssl); wire.Send(Kind.FileHello,ticket); Transport.Expect(wire,Kind.FileReady,2048);
                wire.Send(Kind.FileUpload,Packet.Make(w => { w.Write("cancelled.bin"); w.Write(500000L); }));
                Transport.Expect(wire,Kind.FileReady,2048); wire.Send(Kind.FileChunk,new byte[100]);
            }
            Until(() => Directory.GetFiles(exchange,"*.part").Length==0,"incomplete upload remained");
            Require(!File.Exists(Path.Combine(exchange,"cancelled.bin")),"published partial upload");
            string sample = Path.Combine(dir,"throughput.bin");
            using (var file = File.Create(sample)) for (int i=0; i<24; i++) file.Write(data,0,data.Length);
            var watch = Stopwatch.StartNew();
            using (var fc = new FileClient(link,ticket)) fc.Upload(sample,null);
            watch.Stop();
            double megabits = new FileInfo(sample).Length * 8.0 / 1000000 / watch.Elapsed.TotalSeconds;
            Console.WriteLine("MEASURE  TLS file upload on loopback, {0:0.0} MiB, {1:0.00} s, {2:0.0} Mbps (includes file IO, handshake and SHA-256)",
                new FileInfo(sample).Length/1048576.0,watch.Elapsed.TotalSeconds,megabits);
        }
        private static void Layout(string[] args, string directory, bool live = true)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var controller = new MainController(directory); var window = controller.Window;
            Require(((CheckBox)window.FindName("Temporary")).IsChecked == true &&
                ((CheckBox)window.FindName("AllowClipboard")).IsChecked == true &&
                ((CheckBox)window.FindName("AllowFiles")).IsChecked == true,"new sharing defaults");
            var privateItem = new DataObject(); privateItem.SetText("fixture"); Ui.MarkPrivate(privateItem);
            Require(privateItem.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing",false) && privateItem.GetText()=="fixture","private pasteable invite");
            app.MainWindow = window;
            var root = (FrameworkElement)window.Content;
            foreach (string page in new[] { "Share","Login","Guide","Devices","Files","Wall","Connect" })
            {
                ((Button)window.FindName("Nav"+page)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(((StackPanel)window.FindName("Page"+page)).Visibility == Visibility.Visible,"navigation");
                root.Measure(new System.Windows.Size(930,640)); root.Arrange(new Rect(0,0,930,640)); root.UpdateLayout();
                Require(root.ActualWidth==930 && ((TextBlock)window.FindName("PageTitle")).ActualWidth>0,"layout");
                UpdateHeaderLayoutCheck(window);
                root.Measure(new System.Windows.Size(706,470)); root.Arrange(new Rect(0,0,706,470)); root.UpdateLayout();
                UpdateHeaderLayoutCheck(window);
            }
            Test("unified home page, incoming cross-network setup and automatic numeric ID routing", () => UnifiedConnectionHomeCheck(window));
            Test("GitHub account row and initial login action", () => GitHubAccountRowCheck(window));
            Test("home input text, horizontal scrolling and star spacing at three render scales", () => HomeInputLayout(window));
            if (args.Length == 2 && (args[0]=="--preview" || args[0]=="--layout" || args[0]=="--device-layout" || args[0]=="--recent-layout" || args[0]=="--members-layout"))
            {
                ((TextBlock)window.FindName("Machine")).Text="STUDIO-PC";
                ((TextBlock)window.FindName("Account")).Text="本地账户";
                ((TextBlock)window.FindName("LocalAddress")).Text="192.0.2.24";
                ((TextBlock)window.FindName("LocalNetworkName")).Text="以太网 · 更改";
                ((TextBlock)window.FindName("ShareTitle")).Text="STUDIO-PC   ·   共享已关闭";
                ((TextBox)window.FindName("Invite")).Text="192.0.2.42";
                if (args[0]=="--device-layout")
                {
                    TrustedDevice fixture;
                    DeviceProof.Create(directory,Random(32),Random(32),out fixture);
                    var book = new TrustedDevices(directory);
                    book.Remember(new TrustedDevice(fixture.PublicKey,"STUDIO-LAPTOP"),ShareAccess.Control | ShareAccess.Files);
                    Click(window,"NavDevices"); ((RadioButton)window.FindName("TrustedTab")).IsChecked = true;
                }
                if (args[0]=="--recent-layout")
                {
                    var history = new RecentConnections(directory);
                    history.Record(new Link(IPAddress.Parse("192.0.2.63"),Link.DefaultPort,Random(32),Random(32)),"家中电脑",SessionMode.Watch,false);
                    history.Record(new Link(IPAddress.Parse("192.0.2.42"),Link.DefaultPort,Random(32),Random(32)),"工作室电脑",SessionMode.Files,true);
                    Click(window,"NavDevices"); ((RadioButton)window.FindName("RecentTab")).IsChecked = true;
                }
                if (args[0]=="--members-layout") PreviewHostMembers(controller);
                root.Measure(new System.Windows.Size(930,640)); root.Arrange(new Rect(0,0,930,640));
                root.UpdateLayout(); var bitmap=new RenderTargetBitmap(930,640,96,96,System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render(root); var png=new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
                using (var file=File.Create(args[1])) png.Save(file);
            }
            if (live)
            {
                Test("workbench buttons, pairing, independent file window, two live wall tiles and preferences", () => WorkbenchWindowCheck(controller,directory));
                Test("manual password settings, full invitation challenge and pasted short invite through WPF",()=>ManualUiCheck(directory));
                Test("remote keyboard and context-menu text copy through TLS, WPF and a local paste target",()=>TextCopyWindowCheck(directory));
                Test("gesture-scoped Explorer file clipboard and TLS media paste",()=>FileClipboardWindowCheck(directory));
                Test("typed and pasted invitations, expiry, address retention and password retries through WPF",()=>ConnectionEntryCheck(directory));
                Test("binary, picture, document and archive file transfers in both directions",()=>FileFormatsCheck(directory));
                Test("update button states, offline retry and active-session protection",()=>UpdateWindowCheck(directory));
                Test("upgrade of exchange defaults and persistence of individual opt-outs",()=>ExchangePrefsCheck(directory));
                Test("recent connection controls, fresh password and trust revocation",() => RecentConnectionsWindowCheck(directory));
                Test("multiple files, transfer progress, cancellation and recovery",() => FileBatchCheck(directory));
                Test("local import progress, cancellation, collision and empty files",()=>ImportProgressCheck(directory));
                Test("mixed desktop, explicit collaboration and gesture ownership",()=>MixedCollaborationCheck(directory));
                Test("independent simultaneous approvals and four reserved seats",()=>PendingSeatsCheck(directory));
                Test("live collaboration switch in the workbench",()=>LiveCollaborationUiCheck(directory));
                Test("keyboard focus, shortcut routing and key releases",ViewerKeyboardCheck);
                Test("top-edge pixels, toolbar hit testing and wrapping at three render scales",ViewerChromeCheck);
                Test("interactive split display windows, live crops and read-only scope",()=>ViewerDisplaysUiCheck(directory));
                Test("WPF audio meters, focus, microphone opt-in and output selection",()=>AudioWindowControlsCheck(directory));
                Test("host member controls, isolated files and four collaborating clients",() => HostMemberCheck(directory));
                Test("LAN recommendation and explicit adapter after address changes",() => NetworkPreferenceCheck(directory));
                Test("homepage address picker, saved selection and read-only choices during sharing",() => HomeNetworkPickerCheck(directory));
                Test("frame rate and quality preferences survive migration and restart", () => VideoPreferencesCheck(directory));
                Test("all six native video choices, route changes and history",()=>NativeViewerSettingsCheck(directory));
                Test("all six quality and frame rate combinations through the live WPF toolbar", () => SixFrameRates(directory));
                Test("host approval, trust details and targeted live revocation from the device list", () => ApprovalUi(directory,controller));
                Test("pixel-accurate zoom, scroll coordinates, connection info and remote shortcuts", () => OfficeWindowCheck(directory));
                LiveWindows(directory);
                Test("low quality full-motion TLS stream applied by WPF viewer", () => LowMotion(directory));
            }
            window.Close();
        }
        private static void PumpUntil(Func<bool> ready,string message)
        {
            var next = new DispatcherFrame(); var clock = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
            timer.Tick += (s,e) => { if (ready() || clock.ElapsedMilliseconds>6000) next.Continue = false; };
            timer.Start(); Dispatcher.PushFrame(next); timer.Stop(); Require(ready(),message);
        }
        private static T FindControl<T>(DependencyObject root) where T:DependencyObject
        {
            if (root is T) return (T)root;
            int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i=0;i<count;i++)
            {
                var found=FindControl<T>(System.Windows.Media.VisualTreeHelper.GetChild(root,i)); if (found!=null) return found;
            }
            return null;
        }
        private static void ShowForCheck(Window window)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -24000; window.Top = -24000;
            window.ShowActivated = false; window.ShowInTaskbar = false; window.Show();
        }
        private static void ApprovalUi(string directory, MainController controller)
        {
            TrustedDevice device;
            DeviceProof.Create(directory,Random(32),Random(32),out device);
            foreach (var choice in new[] { AccessDecision.Deny, AccessDecision.AllowOnce, AccessDecision.TrustDevice })
            {
                var request = new ConnectionRequest("127.0.0.1",device,"查看画面");
                var prompt = new ApprovalWindow(request); ShowForCheck(prompt);
                var buttons = FindControl<WrapPanel>(prompt).Children.OfType<Button>().ToArray();
                Require(buttons.Length == 3 && buttons[0].IsDefault && buttons[2].Content.ToString()=="信任这台设备","consent options");
                buttons[(int)choice].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(() => !prompt.IsVisible,"consent window stayed open");
                Require(request.Decision.Result == (Native.InteractiveDesktop() ? choice : AccessDecision.Deny),"local consent result");
            }
            var legacy = new ConnectionRequest("127.0.0.1",null,"查看画面");
            var oldPrompt = new ApprovalWindow(legacy); ShowForCheck(oldPrompt);
            Require(FindControl<WrapPanel>(oldPrompt).Children.Count == 2,"legacy endpoint offered persistent trust");
            oldPrompt.Close(); Require(legacy.Decision.Result == AccessDecision.Deny,"close granted access");
            TrustDirectoryCheck(directory,controller,device);
        }
        private static void LowMotion(string directory)
        {
            var low = Quality.All[0];
            Require(low.DefaultFps == 60 && low.LongEdge == 1280 && low.Jpeg == 64,"low-latency profile");
            using (var scene = new Dib(new DrawSize(2016,1080)))
            {
                using (var pixels = scene.View(new Rectangle(0,0,scene.Width,scene.Height)))
                using (var paint = Graphics.FromImage(pixels))
                {
                    paint.Clear(Color.FromArgb(24,39,52));
                    for (int x=0; x<scene.Width; x+=96)
                    {
                        paint.FillRectangle(Brushes.SlateGray,x,0,37,scene.Height);
                        paint.FillRectangle(Brushes.SteelBlue,x+8,210,31,570);
                    }
                }
                MeasureMotion(directory,scene);
            }
        }
        private static void MeasureMotion(string directory, Dib scene)
        {
            int frame = 0;
            var source = new HostSource {
                Name = "Moving fixture", Available = () => true, Input = () => new ProbeInput(),
                Frames = q => new FrameEncoder(q.SizeFor(new DrawSize(1920,1080)),q.Jpeg,dib => {
                    // A pan moves every tile through the same GDI scaler as a real 1080p desktop.
                    dib.CopyFrom(scene.DC,new Rectangle((++frame * 7) % 96,0,1920,1080),q == Quality.All[0]); Native.GdiFlush();
                })
            };
            using (var host = new HostService(Vault.GetIdentity(directory,false),IPAddress.Loopback,0,new[] { source },false,
                new ExchangeOptions(),true,new TrustedDevices(directory),AllowOnce))
            using (var session = new ViewerConnection(directory))
            {
                session.Open(host.Invitation,0);
                var viewer = new ViewerWindow(session,host.Invitation,0,() => {}); ShowForCheck(viewer);
                try
                {
                    PumpUntil(() => Interlocked.Read(ref session.Frames) >= 20,"live motion warmup");
                    var image = FindControl<System.Windows.Controls.Image>(viewer);
                    var bitmap = (BitmapSource)image.Source;
                    Require(bitmap.PixelWidth == 1280 && bitmap.PixelHeight == 720,"low profile resolution");
                    long before = Interlocked.Read(ref session.Frames); var clock = Stopwatch.StartNew();
                    PumpUntil(() => clock.ElapsedMilliseconds >= 5000,"motion sampling");
                    long count = Interlocked.Read(ref session.Frames) - before; double seconds = clock.Elapsed.TotalSeconds;
                    double fps = count / seconds;
                    Console.WriteLine("MEASURE  1920x1080 synthetic pan -> GDI 1280x720 -> JPEG -> loopback TLS -> WPF viewer: {0} applied in {1:0.000} s, {2:0.00} fps",count,seconds,fps);
                    Require(fps >= 50 && fps <= 63,"60 fps profile outside integration tolerance");
                }
                finally { viewer.Close(); Until(() => host.Peer == null,"motion capture did not stop"); }
            }
        }
        private static void LiveWindows(string directory)
        {
            var sources = new[] { new HostSource { Name = "Screen", Available = () => true, Input = () => new ProbeInput(),
                Frames = q => new FrameEncoder(new DrawSize(467,241),q.Jpeg,d => Paint(d,1)) } };
            var options = new ExchangeOptions {
                Directory = Path.Combine(directory,"ui-files"), ReadClipboard = () => "fixture", WriteClipboard = s => { }
            };
            Directory.CreateDirectory(options.Directory); File.WriteAllText(Path.Combine(options.Directory,"fixture.txt"),"UI fixture");
            using (var host = new HostService(Vault.GetIdentity(directory,false),IPAddress.Loopback,0,sources,true,options,true,new TrustedDevices(directory),AllowOnce))
            using (var session = new ViewerConnection(directory))
            {
                session.Open(host.Invitation,1);
                var viewer = new ViewerWindow(session,host.Invitation,1,() => {}); ShowForCheck(viewer);
                var image = FindControl<System.Windows.Controls.Image>(viewer);
                PumpUntil(() => image != null && image.Source != null,"viewer did not paint the first real session frame");
                var files = new ExchangeWindow(host.Invitation,session.Ticket); ShowForCheck(files);
                var list = FindControl<ListBox>(files);
                PumpUntil(() => list != null && list.Items.Count==1,"file window did not load the remote directory");
                Require(((SharedFile)list.Items[0]).Name=="fixture.txt","file window contents");
                files.Close(); viewer.Close();
            }
        }
    }
}
