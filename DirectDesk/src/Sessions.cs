using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace DirectDesk
{
    internal sealed class HostSource
    {
        internal Display Physical;
        internal string Name;
        internal Func<Quality, IFrames> Frames;
        internal Func<Quality, IFrames> CleanFrames;
        internal Func<CursorState> Cursor;
        internal Func<IRemoteInput> Input;
        internal Func<bool> Available;
        internal static HostSource From(Display display)
        {
            return new HostSource { Physical = display, Name = display.ToString(), Frames = display.Create, CleanFrames=q=>display.Create(q,false),
                Cursor=display.SampleCursor, Input = () => new DesktopInput(display), Available = display.Available };
        }
    }
    internal sealed partial class HostService : IDisposable
    {
        private readonly Identity identity;
        private HostSource[] sources;
        private readonly ExchangeOptions exchange;
        private readonly bool control;
        private readonly Action<ConnectionRequest> confirm;
        private readonly TrustedDevices trusted;
        private readonly ShareAccess access;
        private readonly PairingAuthority pairing;
        private readonly bool temporaryInvites;
        private readonly TcpListener listener;
        private readonly HashSet<TcpClient> clients = new HashSet<TcpClient>();
        private readonly object gate = new object();
        private bool stopped, keyDisposed;
        private sealed class PeerSession
        {
            internal readonly Guid Id = Guid.NewGuid();
            internal TcpClient Socket;
            internal string Address;
            internal TrustedDevice Device;
            internal byte[] FileTicket;
            internal AudioPeer Audio;
            internal SessionMode Mode;
            internal ShareAccess Access;
            internal HostSource[] MultipleDisplays;
            internal volatile bool Closing;
            internal readonly SessionFilePermission FilePermission = new SessionFilePermission();
            internal HostClipboardFiles ClipboardFiles;
            internal readonly Dictionary<TcpClient,string> Transfers = new Dictionary<TcpClient,string>();
            internal string Caption { get { return Device == null ? Address : Device.Name + " · " + Address; } }
        }
        private readonly List<PeerSession> active = new List<PeerSession>();
        private readonly HashSet<ConnectionRequest> pending = new HashSet<ConnectionRequest>();
        private readonly DesktopInputGroup inputGroup = new DesktopInputGroup();
        private readonly RemoteTextCopy clipboardRouter;
        private void UpdateClipboardScope()
        {
            // Called with gate held. File-only and view-only members cannot inject a copy gesture.
            clipboardRouter.SetShared(active.Count(p=>!p.Closing && (p.Access & ShareAccess.Control)!=0)>1);
        }
        private bool allowCollaboration;
        internal bool AllowCollaboration { get { lock(gate) return allowCollaboration; } }
        internal void SetCollaboration(bool allow)
        {
            lock(gate)
            {
                if(stopped || allowCollaboration==allow) return;
                allowCollaboration=allow;
                CancelPending();
            }
            Signal();
        }
        private void CancelPending(TrustedDevice device=null, ShareAccess scope=ShareAccess.View)
        {
            foreach(var request in pending.Where(r=>(r.Access & scope)==scope && (device==null || (r.Device!=null && r.Device.Id==device.Id))).ToArray())
            {
                pending.Remove(request); request.Reply(AccessDecision.Deny);
            }
        }
        private Link invitation;
        internal Link Invitation { get { lock (gate) return invitation; } }
        internal bool HasManualPassword { get { lock(gate) return pairing.Manual; } }
        internal PasswordSetting PasswordConfiguration { get { lock(gate) return pairing.Setting; } }
        internal QuickPassword Quick(bool reveal) { lock(gate) return stopped ? null : reveal ? pairing.Reveal() : pairing.Current; }
        internal DateTime? QuickExpiry { get { lock(gate) return pairing.QuickExpiry; } }
        internal event Action Changed;
        internal string Peer { get { lock (gate) return active.Count == 0 ? null : string.Join("、",active.Select(p => p.Caption)); } }
        private static string PeerAddress(TcpClient client)
        {
            try { return ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString(); } catch { return null; }
        }
        internal HostService(Identity key, IPAddress address, int port, HostSource[] desktops, bool allowControl, ExchangeOptions options,
            bool temporary, TrustedDevices trustedDevices, Action<ConnectionRequest> confirmConnection)
        {
            if (trustedDevices == null || confirmConnection == null) throw new ArgumentNullException();
            identity = key; sources = ValidateSources(desktops); control = allowControl; exchange = options; confirm = confirmConnection; trusted = trustedDevices;
            clipboardRouter=options.CopiedText ?? new RemoteTextCopy();
            allowCollaboration=options.AllowCollaboration;
            audioDevices=options.AudioDevices ?? new SessionAudioDevices();
            systemOutput=new SharedSystemAudio(audioDevices);
            pairing=new PairingAuthority(options.PasswordSetting); temporaryInvites=temporary;
            access = (control ? ShareAccess.Control : 0) |
                (control && options.ReadClipboard != null && options.WriteClipboard != null ? ShareAccess.Clipboard : 0) |
                (control && options.Directory != null ? ShareAccess.Files : 0);
            listener = new TcpListener(address, port);
            try
            {
                listener.ExclusiveAddressUse = true;
                listener.Start(8);
                int actualPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                invitation=NewInvitation(key.Invite(address,actualPort));
                StartThread(Accept, "DirectDesk accept");
            }
            catch { listener.Stop(); key.Dispose(); throw; }
        }
        internal static void StartThread(ThreadStart entry, string name)
        {
            new Thread(entry) { IsBackground = true, Name = name }.Start();
        }
        private void Signal() { var notify = Changed; if (notify != null) notify(); }
        internal HostSource[] SharedSourcesSnapshot { get { lock (gate) return (HostSource[])sources.Clone(); } }
        internal int SharedDisplayCount { get { lock (gate) return sources.Length; } }
        private static HostSource[] ValidateSources(HostSource[] approved)
        {
            if (approved == null || approved.Length == 0 || approved.Length > 32 || approved.Any(s=>s==null))
                throw new ArgumentException("请选择至少一块、最多 32 块屏幕。");
            return (HostSource[])approved.Clone();
        }
        private static bool SameSource(HostSource a,HostSource b)
        {
            if (ReferenceEquals(a,b)) return true;
            return a.Physical!=null && b.Physical!=null && (ReferenceEquals(a.Physical,b.Physical) ||
                (a.Physical.Device==b.Physical.Device && a.Physical.Bounds==b.Physical.Bounds && a.Available() && b.Available()));
        }
        internal void SetSharedDisplays(HostSource[] approvedSources)
        {
            var next=ValidateSources(approvedSources);
            lock (gate)
            {
                if (stopped) throw new InvalidOperationException("共享已关闭。");
                if (!SameSource(sources[0],next[0])) throw new InvalidOperationException("首屏已变更，请重新选择并开启共享。");
                if (sources.Length==next.Length && sources.Zip(next,SameSource).All(same=>same)) return;
                next[0]=sources[0];
                bool hadOtherDisplays=sources.Length>1;
                sources=next;
                if (hadOtherDisplays)
                {
                    CancelPending(null,ShareAccess.OtherDisplays);
                    foreach (var member in active.Where(p=>!p.Closing && p.MultipleDisplays!=null)) CloseMember(member);
                }
            }
            Signal();
        }
        private Link NewInvitation(Link identityLink)
        {
            byte[] token=identity.Token;
            if(temporaryInvites || pairing.Manual) token=Pairing.RandomBytes(32);
            else if(pairing.Setting!=null) using(var hash=new HMACSHA256(identity.Token)) token=hash.ComputeHash(pairing.Setting.Epoch);
            return new Link(identityLink.Address,identityLink.Port,identityLink.Fingerprint,token);
        }
        internal void SetPassword(PasswordSetting setting,Action persist)
        {
            lock(gate)
            {
                if(stopped) throw new InvalidOperationException("共享已关闭，请重试。");
                persist(); pairing.Reset(setting); invitation=NewInvitation(invitation);
                CancelPending();
            }
            Signal();
        }
        internal void RenewTemporary()
        {
            byte[] secret = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(secret);
            lock (gate)
            {
                if (stopped) return;
                invitation = new Link(invitation.Address, invitation.Port, invitation.Fingerprint, secret);
                pairing.Reset(pairing.Setting);
                CancelPending();
            }
            Signal();
        }
        internal void RenewCodes()
        {
            if(temporaryInvites) { RenewTemporary(); return; }
            lock(gate) {
                pairing.Reset(pairing.Setting);
                CancelPending();
            }
            Signal();
        }
        private void Accept()
        {
            try
            {
                while (true)
                {
                    var client = listener.AcceptTcpClient();
                    lock (gate)
                    {
                        if (stopped || clients.Count >= 16) { client.Close(); if (stopped) return; continue; }
                        clients.Add(client);
                    }
                    ThreadPool.QueueUserWorkItem(_ => Handle(client));
                }
            }
            catch (SocketException) { Dispose(); }
            catch (ObjectDisposedException) { }
        }
        private void Handle(TcpClient client)
        {
            try
            {
                client.NoDelay = true; client.ReceiveTimeout = client.SendTimeout = 8000;
                using (var ssl = new SslStream(client.GetStream(), false))
                {
                    ssl.AuthenticateAsServer(identity.Certificate, false, SslProtocols.Tls12, false);
                    var wire = new Wire(ssl);
                    var hello = wire.Read(64);
                    if(hello.Type==Kind.AudioHello) { ServeAudio(client, wire, hello.Data); return; }
                    if (hello.Type == Kind.PairStart || hello.Type == Kind.QuickPairStart)
                    {
                        Packet.Check(hello.Data.Length==32);
                        string address=PeerAddress(client); PasswordProfile profile; Link snapshot; bool modern; Action success;
                        lock(gate)
                        {
                            if(stopped || (exchange.DesktopUnlocked!=null && !exchange.DesktopUnlocked())) { wire.Error("共享已锁定。"); return; }
                            snapshot=invitation; modern=pairing.Manual || hello.Type==Kind.QuickPairStart;
                            profile=pairing.Profile;
                            if(modern && profile==null) { wire.Error("简便口令已到期，请让被控端重新显示或复制口令。"); return; }
                            success=pairing.BeginAttempt(address);
                            if(success==null) { wire.Error("密码尝试过于频繁，请一分钟后再试。"); return; }
                        }
                        if(!modern) {
                            if(Pairing.Serve(wire,hello.Data,snapshot,()=>object.ReferenceEquals(snapshot,Invitation))) lock(gate) success();
                        }
                        else PasswordPairing.Serve(wire,profile,snapshot.Fingerprint,hello.Data,()=>{
                            lock(gate) {
                                byte[] grant=!stopped && invitation==snapshot ? pairing.Issue(profile,address) : null;
                                if(grant!=null) success();
                                return grant;
                            }
                        });
                        return;
                    }
                    if (hello.Type == Kind.FileHello)
                    {
                        PeerSession owner;
                        lock (gate)
                        {
                            owner = stopped ? null : active.Find(p => p.FileTicket != null && Link.Matches(p.FileTicket, hello.Data));
                            if (owner != null && owner.Transfers.Count < 2 &&
                                (exchange.DesktopUnlocked == null || exchange.DesktopUnlocked())) owner.Transfers.Add(client,null);
                            else owner = null;
                        }
                        if (owner == null) { wire.Error("文件通道未开放、已结束或正在使用。"); return; }
                        client.ReceiveTimeout = client.SendTimeout = 30000;
                        FileExchange.Serve(wire, exchange, label => TransferStarted(owner,client,label),
                            (temp,dir,name) => CommitUpload(owner,client,temp,dir,name),owner.ClipboardFiles); return;
                    }
                    Packet.Check(hello.Type == Kind.Hello && hello.Data.Length >= 34);
                    byte version = hello.Data[0];
                    Packet.Check((hello.Data.Length == 34 && (version == 1 || version == 2)) ||
                        (hello.Data.Length == 35 && version == 3 && hello.Data[34] >= 1 && hello.Data[34] <= (byte)SessionMode.Wall) ||
                        (hello.Data.Length == 36 && version == 4 && Quality.AdjustableIn((SessionMode)hello.Data[34])) ||
                        (hello.Data.Length == 36 && version == 5 && hello.Data[34] == (byte)SessionMode.Collaborate) ||
                        (hello.Data.Length == 37 && (version == 6 || version == 7 || version == 8) && hello.Data[34] == (byte)SessionMode.Collaborate &&
                            (hello.Data[36] & ~(byte)(ShareAccess.Files|ShareAccess.Clipboard))==0) ||
                        (hello.Data.Length == 37 && version == 7 && hello.Data[34] == (byte)SessionMode.Desktop && hello.Data[36]==0) ||
                        (hello.Data.Length == 37 && (version == 9 || version == 10) && AudioMediaRules.SessionModeAllowed((SessionMode)hello.Data[34]) &&
                            (hello.Data[34] == (byte)SessionMode.Collaborate ? (hello.Data[36] & ~(byte)(ShareAccess.Files|ShareAccess.Clipboard))==0 : hello.Data[36]==0)));
                    var mode = version >= 3 ? (SessionMode)hello.Data[34] : SessionMode.Desktop;
                    int frameRate = version >= 4 ? Quality.ValidFrameRate(hello.Data[35]) : 0;
                    byte[] secret = new byte[32]; Buffer.BlockCopy(hello.Data, 2, secret, 0, 32);
                    int quality = Quality.Valid(hello.Data[1]);
                    TrustedDevice device = null;
                    if (version >= 2)
                    {
                        byte[] challenge = new byte[32];
                        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(challenge);
                        wire.Send(Kind.DeviceChallenge, challenge);
                        var signed = Transport.Expect(wire, Kind.DeviceSignature, 512);
                        device = DeviceProof.Verify(Invitation.Fingerprint, challenge, signed.Data);
                    }
                    HostSource[] shareSnapshot;
                    lock (gate) shareSnapshot=sources;
                    ShareAccess displayAccess=shareSnapshot.Length>1 ? ShareAccess.OtherDisplays : ShareAccess.View;
                    ShareAccess requested = access | displayAccess;
                    if (mode == SessionMode.Files)
                    {
                        if (exchange.Directory == null) { wire.Error("被控端未开放文件收发。请在被控端的高级设置中启用后重新共享。"); return; }
                        requested = ShareAccess.Files | ShareAccess.FilesOnly;
                    }
                    if (mode == SessionMode.Watch || mode == SessionMode.Wall) requested = ShareAccess.View;
                    if (mode == SessionMode.Collaborate)
                    {
                        if (!control && version<8) { wire.Error("被控端仅允许观看。请选择「仅观看」，或更新控制端后以只读方式加入。"); return; }
                        requested = control ? ShareAccess.Collaborate | ShareAccess.Control : ShareAccess.View;
                        if(version>=6) requested |= access & (ShareAccess)hello.Data[36];
                        if (version == 5)
                        {
                            if (exchange.Directory == null) { wire.Error("被控端未开放文件收发。可取消「申请收发文件」再加入协作。"); return; }
                            requested |= ShareAccess.Files;
                        }
                    }
                    if (version >= 10 && (mode == SessionMode.Watch || mode == SessionMode.Collaborate))
                        requested |= displayAccess;
                    bool files = (requested & ShareAccess.Files) != 0, clipboard = (requested & ShareAccess.Clipboard) != 0;
                    bool input = (requested & ShareAccess.Control) != 0;
                    bool fileClipboard=version>=7 && files && clipboard && input && exchange.CopiedText!=null;
                    if(fileClipboard) requested|=ShareAccess.FileClipboard;
                    var session = new PeerSession { Socket = client, Address = PeerAddress(client), Device = device, Mode = mode, Access = requested };
                    if ((requested & ShareAccess.OtherDisplays)!=0) session.MultipleDisplays=shareSnapshot;
                    if(version>=9) session.Audio=new AudioPeer();
                    if(fileClipboard) session.ClipboardFiles=new HostClipboardFiles();
                    var sessionTicket = new byte[32];
                    if (files) { using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(sessionTicket); session.FileTicket = sessionTicket; }
                    bool paired;
                    string refusal = ClaimDesktop(session, secret, requested, out paired);
                    if (refusal != null) { wire.Error(refusal); return; }
                    Signal();
                    var displays = session.MultipleDisplays ?? new[] { shareSnapshot[0] };
                    if (mode != SessionMode.Files && !displays[0].Available()) { wire.Error("共享的显示器已断开，请在远端重新选择。"); return; }
                    Display overview = null;
                    if (version >= 10 && displays.Length > 1 && displays.All(s => s.Physical != null))
                        overview = Display.Overview(displays.Select(s => s.Physical));
                    client.ReceiveTimeout = client.SendTimeout = 18000;
                    wire.Send(Kind.Welcome, Packet.Make(w => {
                        w.Write(input); w.Write(string.IsNullOrEmpty(exchange.HostAlias) ? Environment.MachineName : exchange.HostAlias + " (" + Environment.MachineName + ")");
                        w.Write(clipboard); w.Write(files); w.Write(sessionTicket);
                        if (mode == SessionMode.Files) w.Write((byte)0);
                        else { w.Write((byte)displays.Length); foreach (var s in displays) w.Write(s.Name); }
                        if (version >= 2) w.Write(paired);
                        if (version >= 3) w.Write((byte)mode);
                        if (version >= 4) w.Write((byte)frameRate);
                        if (session.Audio!=null) { w.Write((byte)GetAudioPolicy(session)); w.Write(session.Audio.Ticket); }
                        if (version >= 10)
                        {
                            w.Write(overview != null);
                            if (overview != null) foreach (var source in displays)
                            {
                                var bounds = source.Physical.Bounds;
                                w.Write(bounds.X); w.Write(bounds.Y); w.Write(bounds.Width); w.Write(bounds.Height);
                            }
                        }
                    }));
                    if (overview != null) displays = displays.Concat(new[] { HostSource.From(overview) }).ToArray();
                    if (mode == SessionMode.Files) RunFileSession(wire,session.FilePermission);
                    else new HostSession(client, wire, displays, input, quality, frameRate, clipboard ? exchange : new ExchangeOptions(),
                        mode, Participants,session.FilePermission,clipboardRouter,session.ClipboardFiles,inputGroup,
                        ()=>!session.Closing,session.Audio==null ? null : (Func<AudioMedia>)(()=>GetAudioPolicy(session))).Run();
                }
            }
            catch (Exception) { /* A malformed or closed connection affects only this client. */ }
            finally
            {
                client.Close();
                bool changed;
                lock (gate)
                {
                    var leaving = active.Find(p => p.Socket == client);
                    changed = leaving != null;
                    if (leaving != null)
                    {
                        active.Remove(leaving); UpdateClipboardScope();
                        if(leaving.Audio!=null) leaving.Audio.Stop();
                        if(leaving.ClipboardFiles!=null) leaving.ClipboardFiles.Clear();
                        foreach (var transfer in leaving.Transfers.Keys) transfer.Close();
                    }
                    foreach (var peer in active)
                    {
                        string description;
                        if (peer.Transfers.TryGetValue(client,out description)) { peer.Transfers.Remove(client); changed |= description != null; }
                    }
                    clients.Remove(client);
                    RetireIdentity();
                }
                if (changed) Signal();
            }
        }
        private void RunFileSession(Wire wire, SessionFilePermission files)
        {
            while (exchange.DesktopUnlocked == null || exchange.DesktopUnlocked())
            {
                var message = wire.Read(8);
                if (message.Type != Kind.Ping || message.Data.Length != 8) return;
                files.OnPing(wire,BitConverter.ToInt64(message.Data,0));
                wire.Send(Kind.Pong, message.Data);
            }
        }
        private string[] Participants()
        {
            lock (gate) return active.Where(p=>!p.Closing).Select(p=>
                (p.Device==null ? "未署名设备" : p.Device.Name+" · "+p.Device.ShortId.Substring(0,9))+
                ((p.Access & ShareAccess.Control)!=0 ? "" : p.Mode==SessionMode.Files ? "（文件）" : "（仅观看）")).ToArray();
        }
        private string ClaimDesktop(PeerSession session, byte[] secret, ShareAccess requested, out bool paired)
        {
            ConnectionRequest request;
            lock (gate)
            {
                string address = session.Address;
                var known = trusted.Find(session.Device);
                if(session.Audio!=null)
                {
                    if(exchange.AllowSystemAudio) requested|=ShareAccess.SystemAudio;
                    if(exchange.AllowMicrophoneMapping && (requested & ShareAccess.Control)!=0) requested|=ShareAccess.MicrophoneMapping;
                    session.Access=requested;
                }
                paired = known != null;
                if (address == null) return "连接已关闭。";
                if (session.MultipleDisplays!=null && !ReferenceEquals(sources,session.MultipleDisplays))
                    return "被控端已更改共享屏幕，请重新连接。";
                if(allowCollaboration && session.Mode==SessionMode.Desktop && (requested & ShareAccess.Control)!=0)
                    session.Access=requested|=ShareAccess.Collaborate;
                bool trustedScope=known!=null && known.Covers(requested);
                bool admission=pairing.Consume(secret,address);
                if (!trustedScope && !admission)
                {
                    if(pairing.Manual) return PasswordPairing.Required;
                    if(known==null && !Link.Matches(invitation.Token,secret)) return "连接码已失效，请从被控端取得本次连接码。";
                }
                if (exchange.DesktopUnlocked != null && !exchange.DesktopUnlocked()) return "被控端已锁屏。";
                if(stopped) return "共享已关闭。";
                if(!allowCollaboration && session.Mode==SessionMode.Collaborate) return "被控端尚未开启多人加入，可在共享首页开启。";
                int occupied=active.Count+pending.Count;
                if(!allowCollaboration && occupied!=0) return "被控端已有连接或授权请求。请在被控端开启「允许多人加入」，现有连接可继续使用。";
                if(occupied>=4) return "多人共享最多四人，当前名额已被在线成员或待确认的连接占用。";
                if (trustedScope)
                {
                    active.Add(session); UpdateClipboardScope(); return null;
                }
                string label = session.Mode == SessionMode.Wall ? "屏幕墙 · 仅观看" : TrustedDevice.Describe(requested);
                request=new ConnectionRequest(address, session.Device, label, requested);
                pending.Add(request);
            }
            try
            {
                confirm(request);
                var answer = request.WaitForReply(session.Socket);
                if (answer == AccessDecision.Deny) return "被控端拒绝了连接，或未在 30 秒内确认。";
                lock (gate)
                {
                    if (stopped || !pending.Remove(request)) return "被控端已取消授权。";
                    if (answer == AccessDecision.TrustDevice) { trusted.Remember(session.Device, requested); paired = true; }
                    active.Add(session); UpdateClipboardScope(); return null;
                }
            }
            finally
            {
                request.Reply(AccessDecision.Deny);
                lock (gate) pending.Remove(request);
            }
        }
        internal void Revoke(TrustedDevice device)
        {
            lock (gate)
            {
                trusted.Forget(device);
                CancelPending(device);
                foreach (var peer in active.Where(p => p.Device != null && p.Device.Id == device.Id)) CloseMember(peer);
            }
        }
        internal void DisconnectOnLock()
        {
            if(exchange.CopiedText!=null) exchange.CopiedText.Cancel();
            lock (gate)
            {
                pairing.Reset(pairing.Setting);
                CancelPending();
                foreach (var peer in active) peer.FileTicket = null;
                foreach (var client in clients) client.Close();
            }
        }
        private void RetireIdentity()
        {
            if (stopped && clients.Count == 0 && !keyDisposed)
            {
                keyDisposed = true; identity.Dispose();
            }
        }
        internal bool TryStopForUpdate()
        {
            lock(gate)
            {
                if(stopped || clients.Count!=0 || pending.Count!=0 || active.Count!=0) return false;
                Dispose(); return true;
            }
        }
        public void Dispose()
        {
            TcpClient[] disconnect;
            if(exchange.CopiedText!=null) exchange.CopiedText.Cancel();
            lock (gate)
            {
                if (stopped) return;
                stopped = true;
                CancelPending();
                disconnect = clients.ToArray(); RetireIdentity();
            }
            listener.Stop();
            foreach (var c in disconnect) c.Close();
        }
    }

    internal sealed class HostSession
    {
        internal const long RosterProbe=long.MinValue+6;
        private readonly TcpClient client;
        private readonly Wire wire;
        private readonly HostSource[] sources;
        private readonly ExchangeOptions exchange;
        private readonly bool canControl;
        private IRemoteInput input;
        private readonly AutoResetEvent credit = new AutoResetEvent(false);
        private readonly ManualResetEvent finished = new ManualResetEvent(false);
        private volatile bool ended;
        private volatile bool enhancedFrames;
        private volatile bool cursorRequested;
        private int appliedPointer;
        private int sent, acknowledged, profile, displaySelection, targetFps;
        private readonly SessionMode mode;
        private readonly Func<string[]> members;
        private readonly SessionFilePermission filePermission;
        private readonly Func<AudioMedia> audioPolicy;
        private readonly Func<bool> allowed;
        private readonly RemoteTextCopy sharedCopy;
        private readonly HostClipboardFiles copiedFiles;
        private readonly DesktopInputGroup.Member memberInput;
        private bool copyNegotiated,fileCopyNegotiated,pasteNegotiated;
        private int copyIntent,controlKeys,shiftKeys;
        internal HostSession(TcpClient tcp, Wire channel, HostSource[] desktops, bool control, int quality, int frameRate, ExchangeOptions options, SessionMode sessionMode, Func<string[]> participantList, SessionFilePermission permission,RemoteTextCopy copy,HostClipboardFiles clipboardFiles,DesktopInputGroup group,Func<bool> stillAllowed,Func<AudioMedia> audioPermission=null)
        {
            client = tcp; wire = channel; sources = desktops; canControl = control; exchange = options; sharedCopy=copy; copiedFiles=clipboardFiles;
            input = control ? desktops[0].Input() : null; profile = quality; targetFps = frameRate; mode = sessionMode; members = participantList; filePermission = permission;
            memberInput=new DesktopInputGroup.Member(group); audioPolicy=audioPermission; allowed=stillAllowed;
        }
        internal void Run()
        {
            HostService.StartThread(ReadCommands, "DirectDesk host input");
            IFrames frames = null; FrameTimer pacing = null;
            try
            {
                var clock = Stopwatch.StartNew();
                pacing = new FrameTimer(finished);
                long geometryCheck = -1000, lastChange = 0;
                int previousProfile = -1, previousSelection = -1;
                bool previousEnhanced = false;
                bool previousSeparate=false;
                CursorState? lastCursor=null;
                while (!ended && allowed())
                {
                    long start = clock.ElapsedMilliseconds;
                    int selection = Volatile.Read(ref displaySelection);
                    int activeMonitor = selection & 255;
                    var source = sources[activeMonitor];
                    if (start - geometryCheck >= 750)
                    {
                        if (!source.Available()) throw new InvalidOperationException("远端显示器设置已变化，请重新开启共享。");
                        geometryCheck = start;
                    }
                    int active = Volatile.Read(ref profile);
                    var quality = mode == SessionMode.Wall ? Quality.Thumbnail : Quality.All[active];
                    bool enhanced = enhancedFrames;
                    bool cursorCapable=cursorRequested && source.Cursor!=null && source.CleanFrames!=null;
                    // Read the applied sequence before sampling the OS cursor, so a stale position never acknowledges a newer move.
                    int applied=Volatile.Read(ref appliedPointer);
                    var cursor=cursorCapable ? source.Cursor() : new CursorState { Role=CursorState.InFrame };
                    cursor.Applied=applied;
                    bool separate=cursorCapable && cursor.Separate;
                    if (Volatile.Read(ref sent) - Volatile.Read(ref acknowledged) >= quality.MaxPendingFrames)
                    {
                        if(separate && previousSeparate && selection==previousSelection && SendCursor(cursor,ref lastCursor)) lastChange=start;
                        credit.WaitOne(separate ? 16 : 150); continue;
                    }
                    long captureStarted = Stopwatch.GetTimestamp();
                    if (active != previousProfile || selection != previousSelection || enhanced != previousEnhanced || separate!=previousSeparate)
                    {
                        if (frames != null) frames.Dispose();
                        frames = separate ? source.CleanFrames(quality) : source.Frames(quality);
                        previousProfile = active; previousEnhanced = enhanced; lastCursor=null;
                        if (selection != previousSelection)
                        {
                            wire.Send(Kind.MonitorReady, new byte[] { (byte)activeMonitor }); previousSelection = selection;
                        }
                        if(previousSeparate && !separate && cursorCapable) SendCursor(cursor,ref lastCursor);
                        previousSeparate=separate;
                    }
                    int sequence = Volatile.Read(ref sent) + 1;
                    byte[] delta = frames.Next(sequence, enhanced);
                    if (!allowed()) break;
                    if (delta != null)
                    {
                        Volatile.Write(ref sent, sequence); wire.Send(Kind.Frame, delta); lastChange = start;
                    }
                    if(separate && SendCursor(cursor,ref lastCursor)) lastChange=start;
                    int fps = Volatile.Read(ref targetFps);
                    if (fps == 0) fps = quality.DefaultFps;
                    if (start - lastChange > 2500) fps = Math.Min(18, fps);
                    pacing.WaitForNext(captureStarted, fps);
                }
            }
            catch (Exception e) { if (!ended) TryError(e.Message); }
            finally
            {
                ended = true; client.Close();
                if (frames != null) frames.Dispose();
                if (pacing != null) pacing.Dispose();
                finished.WaitOne(); finished.Dispose(); credit.Dispose();
            }
        }
        private void TryError(string message) { try { wire.Error(message); } catch (Exception) { } }
        private bool SendCursor(CursorState cursor,ref CursorState? last)
        {
            if(last.HasValue && last.Value.Same(cursor)) return false;
            wire.Send(Kind.CursorState,cursor.Encode()); last=cursor; return true;
        }
        private bool ClipboardInput(bool mayCopy,bool fileKey=false,bool key=false)
        {
            int id=copyNegotiated ? copyIntent : 0; copyIntent=0;
            if(!canControl || !mayCopy) return true;
            return sharedCopy.Input(this,id,SendCopiedText,
                fileKey && fileCopyNegotiated && !filePermission.Blocked ? (Action<int,string[]>)SendCopiedFiles : null,
                key,CopyNotice);
        }
        private void CopyNotice(string message)
        {
            if(!ended && allowed()) wire.Send(Kind.Notice,Encoding.UTF8.GetBytes(message));
        }
        private void RequireSoloClipboard(int scope)
        {
            if((scope&1)!=0 || sharedCopy.Scope!=scope || !allowed() || ended)
                throw new InvalidOperationException("多人控制时，请在远端选中内容按 Ctrl+C 复制到本机。发送文字请用「输入文字」。");
        }
        private void PasteText(byte[] data)
        {
            if(!pasteNegotiated || input==null || !canControl || exchange.WritePaste==null ||
                exchange.ReadClipboard==null || exchange.WriteClipboard==null || !allowed() || ended)
                return;
            // The preceding Ctrl/Shift went through DesktopInputGroup. If another
            // member owned the desktop, we do not have a modifier and must not write.
            if(controlKeys==0 && shiftKeys==0) { BusyInput(); return; }
            string value=new UTF8Encoding(false,true).GetString(data);
            Packet.Check(value.Length>0 && value.IndexOf('\0')<0);
            copyIntent=0;
            if(!sharedCopy.BeginPaste(this)) { CopyNotice("还有复制或粘贴操作未完成，请稍后重试。"); return; }
            try
            {
                var target=exchange.PasteTarget;
                IntPtr original=target==null ? IntPtr.Zero : target();
                Func<bool> current=()=>!ended && allowed() &&
                    (exchange.DesktopUnlocked==null || exchange.DesktopUnlocked()) &&
                    (target==null || (original!=IntPtr.Zero && original==target()));
                uint sequence=Ui.WithClipboardRetry(()=>{
                    if(!current()) return 0u;
                    return exchange.WritePaste(value);
                }).GetAwaiter().GetResult();
                byte key=controlKeys!=0 ? (byte)0x56 : (byte)0x2D;
                bool pasted=false;
                if(!memberInput.Text(()=>{
                    if(!current() || !sharedCopy.ConfirmPaste(this,sequence)) return;
                    try { input.Key(key,true,key==0x2D); }
                    finally { input.Key(key,false,key==0x2D); }
                    pasted=true;
                })) { BusyInput(); return; }
                CopyNotice(pasted ? "已向远端发送粘贴快捷键。" : "远端窗口或剪贴板已变化，已停止粘贴。");
            }
            catch(Exception) { CopyNotice("远端未能粘贴文字，请检查输入位置和剪贴板后重试。"); }
        }
        private void SendCopiedText(int id,string text)
        {
            if(!ended && allowed() && (exchange.DesktopUnlocked==null || exchange.DesktopUnlocked()))
            {
                if(copiedFiles!=null) copiedFiles.ForgetSelection();
                wire.Send(Kind.ClipboardCopyResult,Packet.Make(w=>{ w.Write(id); w.Write(Encoding.UTF8.GetBytes(text)); }));
            }
        }
        private void SendCopiedFiles(int id,string[] paths)
        {
            if(ended || !allowed() || filePermission.Blocked || (exchange.DesktopUnlocked!=null && !exchange.DesktopUnlocked())) return;
            try
            {
                var offer=copiedFiles.Offer(id,paths);
                if(!ended && allowed() && !filePermission.Blocked) wire.Send(Kind.ClipboardFileOffer,offer.Encode());
            }
            catch(Exception error)
            {
                if(!ended && !filePermission.Blocked)
                    wire.Send(Kind.Notice,Encoding.UTF8.GetBytes(error is InvalidDataException ? error.Message : "未能读取所选文件，请确认它仍在原处且可读取，然后重新复制。"));
            }
        }
        private void ReadCommands()
        {
            string lastRoster = null;
            AudioMedia? lastAudioPolicy=null;
            bool showRoster=mode==SessionMode.Collaborate;
            bool sendScope=false; int lastScope=-1;
            try
            {
                while (!ended)
                {
                    var p = wire.Read(Packet.TextMax);
                    if (ended || !allowed()) break;
                    switch (p.Type)
                    {
                        case Kind.Ack:
                            Packet.Check(p.Data.Length == 4);
                            int ack = BitConverter.ToInt32(p.Data, 0);
                            Packet.Check(ack == Volatile.Read(ref acknowledged) + 1 && ack <= Volatile.Read(ref sent));
                            Volatile.Write(ref acknowledged, ack); credit.Set(); break;
                        case Kind.Ping:
                            Packet.Check(p.Data.Length == 8);
                            long stamp = BitConverter.ToInt64(p.Data,0);
                            if (stamp>=0) memberInput.RetryPointerReleases();
                            if(stamp>=0 && audioPolicy!=null)
                            {
                                AudioMedia value=audioPolicy();
                                if(lastAudioPolicy!=value) { wire.Send(Kind.AudioPolicy,new[]{(byte)value}); lastAudioPolicy=value; }
                            }
                            if(stamp==RosterProbe && (mode==SessionMode.Desktop || mode==SessionMode.Watch)) showRoster=true;
                            if(stamp==RemoteTextCopy.Probe && canControl && exchange.CopiedText!=null)
                            { copyNegotiated=true; wire.Send(Kind.ClipboardCopyReady,new byte[0]); }
                            if(stamp==RemoteTextCopy.PasteProbe && canControl && exchange.WritePaste!=null &&
                                exchange.CopiedText!=null && exchange.ReadClipboard!=null && exchange.WriteClipboard!=null)
                            { pasteNegotiated=true; wire.Send(Kind.PasteReady,new byte[0]); }
                            if(stamp==RemoteTextCopy.ScopeProbe && canControl && exchange.ReadClipboard!=null) sendScope=true;
                            if(sendScope && (stamp>=0 || stamp==RemoteTextCopy.ScopeProbe))
                            {
                                int scope=sharedCopy.Scope;
                                if(lastScope!=scope) { wire.Send(Kind.ClipboardScope,new[]{(byte)(scope&1)}); lastScope=scope; }
                            }
                            if(stamp==ClipboardFileOffer.Probe && copyNegotiated && copiedFiles!=null && !filePermission.Blocked)
                            { fileCopyNegotiated=true; wire.Send(Kind.ClipboardFilesReady,new byte[0]); }
                            if(stamp==CursorState.Probe && mode!=SessionMode.Wall) cursorRequested=true;
                            filePermission.OnPing(wire,stamp);
                            if (stamp == DesktopFormat.FeatureProbe)
                            {
                                wire.Send(Kind.ConnectionInfo, Packet.Make(w => { w.Write(DesktopFormat.Version); w.Write(Environment.UserName); }));
                                enhancedFrames = true;
                            }
                            else
                            {
                                wire.Send(Kind.Pong, p.Data);
                                if (showRoster)
                                {
                                    var roster = members(); string value = string.Join("、",roster);
                                    if (roster.Length!=0 && value != lastRoster)
                                    {
                                        wire.Send(Kind.Participants, Packet.Make(w => { w.Write((byte)roster.Length); foreach (string name in roster) w.Write(name); }));
                                        lastRoster = value;
                                    }
                                }
                            }
                            break;
                        case Kind.Profile: Packet.Check(p.Data.Length == 1); Volatile.Write(ref profile, Quality.Valid(p.Data[0])); break;
                        case Kind.FrameRate:
                            Packet.Check(targetFps != 0 && p.Data.Length == 1);
                            Volatile.Write(ref targetFps,Quality.ValidFrameRate(p.Data[0])); wire.Send(Kind.FrameRate,p.Data); break;
                        case Kind.Monitor:
                            Packet.Check(p.Data.Length == 1 && p.Data[0] < sources.Length);
                            int oldSelection = Volatile.Read(ref displaySelection);
                            if (p.Data[0] != (oldSelection & 255))
                            {
                                ReleaseInput();
                                input = canControl ? sources[p.Data[0]].Input() : null;
                            }
                            // Preserve a new full frame even when two quick switches return to the same index.
                            Volatile.Write(ref displaySelection, unchecked((oldSelection & ~255) + 256) | p.Data[0]);
                            credit.Set();
                            break;
                        case Kind.PasteText: PasteText(p.Data); break;
                        case Kind.ClipboardCopyIntent:
                            Packet.Check(copyNegotiated && p.Data.Length==4); copyIntent=BitConverter.ToInt32(p.Data,0); Packet.Check(copyIntent>0); break;
                        case Kind.ClipGet:
                        case Kind.ClipPut:
                            if (!canControl || exchange.ReadClipboard == null || exchange.WriteClipboard == null) break;
                            try
                            {
                                int manualScope=sharedCopy.Scope;
                                RequireSoloClipboard(manualScope);
                                if (p.Type == Kind.ClipGet)
                                {
                                    string value=Ui.WithClipboardRetry(()=>{ RequireSoloClipboard(manualScope); return exchange.ReadClipboard(); }).GetAwaiter().GetResult();
                                    RequireSoloClipboard(manualScope);
                                    byte[] textBytes = Encoding.UTF8.GetBytes(value);
                                    if (textBytes.Length > Packet.TextMax) throw new InvalidOperationException("剪贴板文本超过 256 KiB。");
                                    wire.Send(Kind.ClipData, textBytes);
                                }
                                else
                                {
                                    sharedCopy.Cancel(this);
                                    string incomingText=new UTF8Encoding(false,true).GetString(p.Data);
                                    Ui.WithClipboardRetry(()=>{ RequireSoloClipboard(manualScope); exchange.WriteClipboard(incomingText); return true; }).GetAwaiter().GetResult();
                                    wire.Send(Kind.Notice, Encoding.UTF8.GetBytes("已写入远端剪贴板，可在远端按 Ctrl+V 粘贴。"));
                                }
                            }
                            catch (Exception e) { wire.Send(Kind.Notice, Encoding.UTF8.GetBytes(e.GetBaseException().Message)); }
                            break;
                        case Kind.TrackedPointer:
                        case Kind.Pointer:
                            bool tracked=p.Type==Kind.TrackedPointer;
                            Packet.Check(p.Data.Length == (tracked ? 13 : 9) && p.Data[0] <= (byte)PointerAction.Wheel);
                            int inputId=tracked ? BitConverter.ToInt32(p.Data,9) : 0;
                            if(tracked) Packet.Check(cursorRequested && input!=null && inputId>Volatile.Read(ref appliedPointer));
                            var pointer=(PointerAction)p.Data[0];
                            ushort px=BitConverter.ToUInt16(p.Data,1), py=BitConverter.ToUInt16(p.Data,3);
                            var physical=sources[Volatile.Read(ref displaySelection) & 255].Physical;
                            bool release=pointer==PointerAction.LeftUp || pointer==PointerAction.RightUp || pointer==PointerAction.MiddleUp;
                            if(input!=null && (release || physical==null || !physical.IsOverview || physical.ContainsPointer(px,py)))
                            {
                                bool arm=pointer!=PointerAction.Move;
                                int wheel=Math.Max(-12000,Math.Min(12000,BitConverter.ToInt32(p.Data,5)));
                                var result=memberInput.Pointer(pointer,()=>{
                                    if(arm) { arm=false; ClipboardInput(pointer==PointerAction.LeftDown || pointer==PointerAction.LeftUp); }
                                    return input.Pointer(pointer,px,py,wheel);
                                });
                                if(result==DesktopInputGroup.Result.Restricted) PointerRestricted(pointer);
                                else if(result==DesktopInputGroup.Result.Busy && pointer!=PointerAction.Move) BusyInput();
                                else if(result==DesktopInputGroup.Result.Applied && pointer==PointerAction.Move && pointerWarningVisible)
                                {
                                    pointerWarningVisible=false;
                                    wire.Send(Kind.Notice,Encoding.UTF8.GetBytes("远端鼠标已恢复。"));
                                }
                            }
                            if(tracked) Volatile.Write(ref appliedPointer,inputId);
                            break;
                        case Kind.Key:
                            Packet.Check(p.Data.Length == 3 && p.Data[0] != 0 && p.Data[1] <= 1 && p.Data[2] <= 1);
                            byte vk=p.Data[0]; bool down=p.Data[1]!=0,extended=p.Data[2]!=0;
                            string refusal=null;
                            if(input!=null && !memberInput.TryKey(vk,down,extended,()=>{
                                int ctrl=vk==0x11 ? 1 : vk==0xA2 ? 2 : vk==0xA3 ? 4 : 0;
                                int shift=vk==0x10 ? 1 : vk==0xA0 ? 2 : vk==0xA1 ? 4 : 0;
                                if(down) { controlKeys|=ctrl; shiftKeys|=shift; }
                                else { controlKeys&=~ctrl; shiftKeys&=~shift; }
                                bool copyKey=down && RemoteTextCopy.CopyKey(vk,controlKeys!=0);
                                if(!ClipboardInput(copyKey,copyKey && (vk==0x43 || vk==0x2D),true))
                                {
                                    refusal="另一位成员正在复制。请稍后再按 Ctrl+C。";
                                    return false;
                                }
                                if(down && ((vk==0x56 && controlKeys!=0) || (vk==0x2D && shiftKeys!=0 && controlKeys==0)) &&
                                    !sharedCopy.CanPaste(this))
                                {
                                    refusal="当前远端剪贴板不属于本次复制。请重新复制，或用「输入文字」发送本机内容。";
                                    return false;
                                }
                                input.Key(vk,down,extended);
                                return true;
                            }))
                            {
                                if(refusal!=null) CopyNotice(refusal); else BusyInput();
                            }
                            break;
                        case Kind.Text:
                            string text = new UTF8Encoding(false, true).GetString(p.Data);
                            Packet.Check(text.Length <= 2048);
                            if(input!=null && !memberInput.Text(()=>{ ClipboardInput(false); input.Text(text); })) BusyInput();
                            break;
                        case Kind.Release: Packet.Check(p.Data.Length == 0); ReleaseInput(); break;
                        default: throw new InvalidDataException("会话命令无效。");
                    }
                }
            }
            catch (Exception e) { if (!ended && !(e is IOException)) TryError(e.Message); }
            finally
            {
                ended = true; sharedCopy.Disconnect(this); client.Close();
                try { ReleaseInput(); }
                finally { credit.Set(); finished.Set(); }
            }
        }
        private int? lastBusyInput;
        private int? lastPointerNotice;
        private bool pointerWarningVisible;
        private void PointerRestricted(PointerAction action)
        {
            if (action!=PointerAction.Move) sharedCopy.CancelPointer(this);
            copyIntent=0;
            int now=Environment.TickCount;
            if(lastPointerNotice.HasValue && unchecked((uint)(now-lastPointerNotice.Value))<5000) return;
            lastPointerNotice=now; pointerWarningVisible=true;
            wire.Send(Kind.Notice,Encoding.UTF8.GetBytes("远端 Windows 暂时限制了鼠标操作。连接仍在，限制解除后可继续操作。"));
        }
        private void BusyInput()
        {
            copyIntent=0;
            int now=Environment.TickCount;
            if(lastBusyInput.HasValue && unchecked((uint)(now-lastBusyInput.Value))<2000) return;
            lastBusyInput=now;
            wire.Send(Kind.Notice,Encoding.UTF8.GetBytes("另一位成员正在按组合键或拖动鼠标，请松开按键后重试。"));
        }
        private void ReleaseInput()
        {
            copyIntent=controlKeys=shiftKeys=0;
            if(input!=null) memberInput.Release(input.Release);
        }
    }

    internal sealed partial class ViewerConnection : IDisposable
    {
        private readonly string identityDirectory;
        internal Action<string> Identified;
        internal string StorageDirectory { get { return identityDirectory; } }
        internal ViewerConnection(string directory,SessionAudioDevices devices=null) { identityDirectory = directory; audioDevices=devices ?? new SessionAudioDevices(); }
        private TcpClient client;
        private readonly object gate = new object();
        private readonly LinkedList<Packet> outgoing = new LinkedList<Packet>();
        private SslStream ssl;
        private Wire wire;
        private volatile bool closed;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        internal bool CanClipboard;
        internal volatile bool AutomaticCopy;
        internal volatile int ClipboardScope=-1; // Unknown on older hosts. 0 = solo, 1 = multiple controllers.
        internal Action<int,string> CopiedTextReceived;
        internal volatile bool ClipboardFilesReady;
        internal Action<ClipboardFileOffer> CopiedFilesReceived;
        internal volatile bool CanFiles;
        internal volatile bool EnhancedFrames;
        internal Action<CursorState> CursorChanged;
        internal volatile bool SeparateCursor;
        private int nextPointer;
        internal volatile string RemoteUser;
        internal volatile string[] Participants;
        private SessionMode sessionMode;
        internal byte[] Ticket;
        internal string[] Monitors;
        internal System.Drawing.Rectangle[] MonitorBounds = new System.Drawing.Rectangle[0];
        internal int OverviewIndex { get { return MonitorBounds.Length > 1 ? MonitorBounds.Length : -1; } }
        internal Action<string> ClipboardReceived, Notice;
        internal Action FileAccessStopped;
        internal Action<int> MonitorChanged;
        internal string HostName { get; private set; }
        internal bool CanControl { get; private set; }
        internal bool Paired { get; private set; }
        internal bool IndependentFrameRate { get; private set; }
        internal volatile int TargetFps;
        internal long InboundBytes, Frames, Latency = -1;
        internal void Open(Link invite, int quality)
        { OpenMode(invite, quality, SessionMode.Desktop); }
        internal void OpenMode(Link invite, int quality, SessionMode mode)
        { OpenVideo(invite,quality,mode,Quality.All[Quality.Valid(quality)].DefaultFps); }
        private void ConnectTransport(Link invite)
        {
            var socket = new TcpClient(AddressFamily.InterNetwork);
            lock (gate)
            {
                if (closed) { socket.Close(); throw new ObjectDisposedException("ViewerConnection"); }
                client = socket;
            }
            var channel = Transport.Connect(socket,invite);
            lock (gate)
            {
                if (closed) { channel.Dispose(); throw new ObjectDisposedException("ViewerConnection"); }
                ssl = channel; wire = new Wire(channel);
            }
        }
        private Packet BeginHello(Link invite, int quality, SessionMode mode, byte version, int fps,ShareAccess extras=ShareAccess.View)
        {
            wire.Send(Kind.Hello, Packet.Make(w => {
                w.Write(version); w.Write((byte)quality); w.Write(invite.Token);
                if (version >= 3) w.Write((byte)mode);
                if (version >= 4) w.Write((byte)fps);
                if (version>=6) w.Write((byte)extras);
            }));
            return Transport.Expect(wire,Kind.DeviceChallenge,256);
        }
        private static bool PeerClosed(IOException error)
        {
            if (error is EndOfStreamException) return true;
            var socket = error.GetBaseException() as SocketException;
            return socket != null && (socket.SocketErrorCode == SocketError.ConnectionReset || socket.SocketErrorCode == SocketError.ConnectionAborted);
        }
        private void ReconnectTransport(Link invite)
        { ssl.Dispose(); client.Close(); ConnectTransport(invite); }
        private Packet CompleteHello(Link invite,Packet challenge)
        {
            TrustedDevice local;
            wire.Send(Kind.DeviceSignature,DeviceProof.Create(identityDirectory,invite.Fingerprint,challenge.Data,out local));
            if(Identified!=null) Identified(local.ShortId);
            client.ReceiveTimeout=(ConnectionRequest.TimeoutSeconds+8)*1000;
            return wire.Read(16384);
        }
        internal void OpenVideo(Link invite, int quality, SessionMode mode, int fps)
        { OpenVideo(invite,quality,mode,fps,mode==SessionMode.Collaborate ? ShareAccess.Files|ShareAccess.Clipboard : ShareAccess.View); }
        internal void OpenVideo(Link invite, int quality, SessionMode mode, int fps, bool requestTeamFiles)
        { OpenSession(invite,quality,mode,fps,requestTeamFiles ? ShareAccess.Files : ShareAccess.View,(byte)(requestTeamFiles ? 5 : 4)); }
        internal void OpenVideo(Link invite,int quality,SessionMode mode,int fps,ShareAccess extras)
        {
            bool fileClipboard=mode==SessionMode.Desktop || (mode==SessionMode.Collaborate && extras==(ShareAccess.Files|ShareAccess.Clipboard));
            OpenSession(invite,quality,mode,fps,extras,(byte)(mode==SessionMode.Collaborate ? 8 : fileClipboard ? 7 : 4));
        }
        private void OpenSession(Link invite,int quality,SessionMode mode,int fps,ShareAccess extras,byte version)
        {
            try
            {
                Quality.Valid(quality); Quality.ValidFrameRate(fps);
                if ((extras & ~(ShareAccess.Files|ShareAccess.Clipboard))!=0 || (extras!=0 && mode!=SessionMode.Collaborate))
                    throw new ArgumentException("仅多人协作支持单独申请剪贴板和文件权限。");
                ConnectTransport(invite);
                bool scoped = mode != SessionMode.Desktop; sessionMode = mode;
                bool optionalTeam=mode==SessionMode.Collaborate && version>=6;
                Packet challenge = null;
                if(AudioMediaRules.SessionModeAllowed(mode) && (version==8 || version==7 || (version==4 && mode==SessionMode.Watch)))
                {
                    for (byte offer = 10; offer >= 9; offer--)
                    {
                        try { challenge=BeginHello(invite,quality,mode,offer,fps,extras); version=offer; break; }
                        catch(IOException error) { if(!PeerClosed(error)) throw; ReconnectTransport(invite); }
                    }
                }
                if(version==8)
                {
                    try { challenge=BeginHello(invite,quality,mode,version,fps,extras); }
                    catch(IOException error)
                    {
                        if(!PeerClosed(error)) throw;
                        ReconnectTransport(invite); version=(byte)(extras==(ShareAccess.Files|ShareAccess.Clipboard) ? 7 : 6);
                    }
                }
                if(challenge==null && version==7)
                {
                    try { challenge=BeginHello(invite,quality,mode,version,fps,extras); }
                    catch(IOException error)
                    {
                        if(!PeerClosed(error)) throw;
                        ReconnectTransport(invite); version=(byte)(mode==SessionMode.Collaborate ? 6 : 4);
                    }
                }
                if (challenge==null && Quality.AdjustableIn(mode))
                {
                    try { challenge = BeginHello(invite,quality,mode,version,fps,extras); }
                    catch (IOException e)
                    {
                        // Legacy hosts close an unknown hello before asking for a device proof or local consent.
                        if (!PeerClosed(e)) throw;
                        if (version==5) throw new IOException("对方未完成协作文件握手。双方升级到 1.5 或取消「申请收发文件」后重试。");
                        ReconnectTransport(invite);
                        if(version==6)
                        {
                            if((extras & ShareAccess.Files)!=0)
                            {
                                version=5; extras=ShareAccess.Files;
                                try { challenge=BeginHello(invite,quality,mode,version,fps); }
                                catch(IOException old) { if(!PeerClosed(old)) throw; ReconnectTransport(invite); }
                            }
                            if(challenge==null)
                            {
                                version=4; extras=ShareAccess.View;
                                try { challenge=BeginHello(invite,quality,mode,version,fps); }
                                catch(IOException old) { if(!PeerClosed(old)) throw; ReconnectTransport(invite); }
                            }
                        }
                    }
                }
                bool independent = challenge != null;
                if (!independent)
                {
                    try { challenge = BeginHello(invite,quality,mode,(byte)(scoped ? 3 : 2),fps); }
                    catch (IOException) { throw new IOException(scoped ? "被控端未完成专用模式握手。请确认对方已开启共享，并升级至 1.3 或更高版本。" : "被控端未完成设备验证。请确认两端都已更新至 1.1 或更高版本。"); }
                }
                var response=CompleteHello(invite,challenge);
                // 1.5 rejects optional file access before requesting consent. Retry the lower scope only for that explicit result.
                if(optionalTeam && version==5 && response.Type==Kind.Error &&
                    Encoding.UTF8.GetString(response.Data)=="被控端未开放文件收发。可取消「申请收发文件」再加入协作。")
                {
                    version=4; extras=ShareAccess.View; ReconnectTransport(invite);
                    response=CompleteHello(invite,BeginHello(invite,quality,mode,version,fps));
                }
                CheckError(response);
                Packet.Check(response.Type == Kind.Welcome);
                using (var r = Packet.Reader(response.Data))
                {
                    CanControl = r.ReadBoolean(); HostName = r.ReadString();
                    CanClipboard = r.ReadBoolean(); CanFiles = r.ReadBoolean(); Ticket = r.ReadBytes(32);
                    int n = r.ReadByte(); Packet.Check(mode == SessionMode.Files ? n == 0 : n > 0 && n <= 32);
                    Monitors = new string[n]; for (int i = 0; i < n; i++) Monitors[i] = r.ReadString();
                    Paired = r.ReadBoolean();
                    if (independent || scoped) Packet.Check(r.ReadByte() == (byte)mode);
                    if (scoped)
                    {
                        if(mode==SessionMode.Collaborate) Packet.Check((CanControl || (version>=8 && !CanClipboard && !CanFiles)) &&
                            (!CanClipboard || (extras & ShareAccess.Clipboard)!=0) && (!CanFiles || (extras & ShareAccess.Files)!=0) &&
                            (version!=5 || CanFiles));
                        else Packet.Check(!CanClipboard && !CanControl && CanFiles==(mode==SessionMode.Files));
                    }
                    if (independent) Packet.Check(r.ReadByte() == fps);
                    if(version>=9) SetAudioWelcome(invite, (AudioMedia)r.ReadByte(), r.ReadBytes(32));
                    if (version >= 10)
                    {
                        byte layout = r.ReadByte();
                        Packet.Check(layout <= 1);
                        if (layout == 1)
                        {
                            Packet.Check(n > 1 && r.BaseStream.Length-r.BaseStream.Position == n * 16);
                            var bounds = new System.Drawing.Rectangle[n];
                            for (int i = 0; i < n; i++)
                                bounds[i] = new System.Drawing.Rectangle(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
                            Packet.Check(DesktopLayout.ValidBounds(bounds));
                            MonitorBounds = bounds;
                        }
                    }
                    Packet.Check(HostName.Length <= 255 && r.BaseStream.Position == r.BaseStream.Length);
                }
                IndependentFrameRate = independent;
                TargetFps = independent ? fps : (mode == SessionMode.Wall ? Quality.Thumbnail.DefaultFps : mode == SessionMode.Files ? 0 : Quality.All[quality].DefaultFps);
                client.ReceiveTimeout = client.SendTimeout = 18000;
            }
            catch { Dispose(); throw; }
        }
        private static void CheckError(Packet p)
        {
            if(p.Type!=Kind.Error) return;
            string reason=Encoding.UTF8.GetString(p.Data);
            if(reason==PasswordPairing.Required) throw new PasswordRequiredException();
            throw new InvalidOperationException(reason);
        }
        internal void SetQuality(int index)
        {
            var quality = Quality.All[Quality.Valid(index)];
            if (!IndependentFrameRate) TargetFps = quality.DefaultFps;
            Queue(Kind.Profile,new byte[] { (byte)index });
        }
        internal void SelectMonitor(int index)
        {
            if (index < 0 || Monitors == null || (index >= Monitors.Length && index != OverviewIndex))
                throw new ArgumentOutOfRangeException("index");
            Queue(Kind.Monitor, new[] { (byte)index });
        }
        internal void SetFrameRate(int fps)
        {
            if (!IndependentFrameRate) throw new InvalidOperationException("被控端按画质使用固定帧率。");
            Queue(Kind.FrameRate,new byte[] { (byte)Quality.ValidFrameRate(fps) });
        }
        internal void Receive(Action<byte[]> display)
        {
            HostService.StartThread(Transmit, "DirectDesk viewer output");
            try
            {
                int expected = 1;
                while (!closed)
                {
                    var p = wire.Read(Packet.FrameMax);
                    Interlocked.Add(ref InboundBytes, 5 + p.Data.Length); CheckError(p);
                    if(p.Type==Kind.AudioPolicy)
                    {
                        Packet.Check(AudioSupported && p.Data.Length==1);
                        UpdateAudioPolicy((AudioMedia)p.Data[0]);
                    }
                    else if (p.Type == Kind.ConnectionInfo)
                    {
                        using (var info = Packet.Reader(p.Data))
                        {
                            Packet.Check(info.ReadByte() == DesktopFormat.Version);
                            string user = info.ReadString();
                            Packet.Check(user.Length <= 256 && info.BaseStream.Position == p.Data.Length);
                            RemoteUser = user; EnhancedFrames = true;
                        }
                    }
                    else if(p.Type==Kind.CursorState)
                    {
                        var change=CursorChanged;
                        Packet.Check(change!=null && sessionMode!=SessionMode.Files && sessionMode!=SessionMode.Wall);
                        var cursor=CursorState.Decode(p.Data); Packet.Check(cursor.Applied<=Volatile.Read(ref nextPointer));
                        SeparateCursor=cursor.Separate; change(cursor);
                    }
                    else if (p.Type == Kind.FrameRate)
                    {
                        Packet.Check(IndependentFrameRate && p.Data.Length == 1);
                        TargetFps = Quality.ValidFrameRate(p.Data[0]);
                    }
                    else if (p.Type == Kind.FilesStopped)
                    {
                        Packet.Check(p.Data.Length == 0 && CanFiles);
                        CanFiles = false;
                        var stopped = FileAccessStopped; if (stopped != null) stopped();
                    }
                    else if (p.Type == Kind.Participants)
                    {
                        Packet.Check(sessionMode==SessionMode.Collaborate || sessionMode==SessionMode.Desktop || sessionMode==SessionMode.Watch);
                        using (var r = Packet.Reader(p.Data))
                        {
                            int count = r.ReadByte(); Packet.Check(count >= 1 && count <= 4);
                            var names = new string[count];
                            for (int i = 0; i < count; i++) { names[i] = r.ReadString(); Packet.Check(names[i].Length <= 96); }
                            Packet.Check(r.BaseStream.Position == p.Data.Length); Participants = names;
                        }
                    }
                    else if (p.Type == Kind.Pong)
                    {
                        Packet.Check(p.Data.Length == 8);
                        long stamp = BitConverter.ToInt64(p.Data, 0);
                        if (stamp < 0) PasteReply(stamp);
                        if (stamp >= 0) Interlocked.Exchange(ref Latency, Math.Max(0, clock.ElapsedMilliseconds - stamp));
                    }
                    else if (p.Type == Kind.MonitorReady)
                    {
                        Packet.Check(p.Data.Length == 1 && (p.Data[0] < Monitors.Length || p.Data[0] == OverviewIndex));
                        SeparateCursor=false;
                        if (MonitorChanged != null) MonitorChanged(p.Data[0]);
                    }
                    else if(p.Type==Kind.PasteReady)
                    {
                        Packet.Check(CanControl && CanClipboard && p.Data.Length==0);
                        CanPasteText=true;
                    }
                    else if(p.Type==Kind.ClipboardScope)
                    {
                        Packet.Check(CanControl && CanClipboard && p.Data.Length==1 && p.Data[0]<=1);
                        ClipboardScope=p.Data[0];
                    }
                    else if(p.Type==Kind.ClipboardCopyReady)
                    {
                        Packet.Check(CanControl && CanClipboard && CopiedTextReceived!=null && p.Data.Length==0); AutomaticCopy=true;
                    }
                    else if(p.Type==Kind.ClipboardCopyResult)
                    {
                        Packet.Check(AutomaticCopy && p.Data.Length>4);
                        int id=BitConverter.ToInt32(p.Data,0); Packet.Check(id>0);
                        CopiedTextReceived(id,new UTF8Encoding(false,true).GetString(p.Data,4,p.Data.Length-4));
                    }
                    else if(p.Type==Kind.ClipboardFilesReady)
                    {
                        Packet.Check(AutomaticCopy && CopiedFilesReceived!=null && p.Data.Length==0);
                        ClipboardFilesReady=true;
                    }
                    else if(p.Type==Kind.ClipboardFileOffer)
                    {
                        Packet.Check(ClipboardFilesReady);
                        if(CanFiles) CopiedFilesReceived(ClipboardFileOffer.Decode(p.Data));
                    }
                    else if (p.Type == Kind.ClipData)
                    {
                        if (CanClipboard && ClipboardReceived != null) ClipboardReceived(Encoding.UTF8.GetString(p.Data));
                    }
                    else if (p.Type == Kind.Notice)
                    {
                        string message=Encoding.UTF8.GetString(p.Data);
                        if (!PasteNotice(message) && Notice != null) Notice(message);
                    }
                    else
                    {
                        Packet.Check(p.Type == Kind.Frame && p.Data.Length >= 10 && BitConverter.ToInt32(p.Data, 0) == expected);
                        display(p.Data);
                        Interlocked.Increment(ref Frames);
                        Queue(Kind.Ack, BitConverter.GetBytes(expected++));
                    }
                }
            }
            finally { Dispose(); }
        }
        internal int SendPointer(PointerAction action,ushort x,ushort y,int wheel)
        {
            int id=SeparateCursor ? Interlocked.Increment(ref nextPointer) : 0;
            Queue(id==0 ? Kind.Pointer : Kind.TrackedPointer,Packet.Make(w=>{
                w.Write((byte)action); w.Write(x); w.Write(y); w.Write(wheel); if(id!=0) w.Write(id);
            }));
            return id;
        }
        internal void Queue(Kind kind, byte[] data)
        {
            bool overflow = false;
            lock (gate)
            {
                if (closed) return;
                if ((kind == Kind.Pointer || kind==Kind.TrackedPointer) && data[0] == (byte)PointerAction.Move && outgoing.Last != null
                    && outgoing.Last.Value.Type == kind && outgoing.Last.Value.Data[0] == (byte)PointerAction.Move)
                    outgoing.RemoveLast();
                if (outgoing.Count >= 512) overflow = true;
                else { outgoing.AddLast(new Packet(kind, data)); Monitor.Pulse(gate); }
            }
            if (overflow) Dispose();
        }
        private void Transmit()
        {
            try
            {
                wire.Send(Kind.Ping, BitConverter.GetBytes(DesktopFormat.FeatureProbe));
                if(sessionMode==SessionMode.Desktop || sessionMode==SessionMode.Watch) wire.Send(Kind.Ping,BitConverter.GetBytes(HostSession.RosterProbe));
                if(CanControl && CanClipboard && CopiedTextReceived!=null) wire.Send(Kind.Ping,BitConverter.GetBytes(RemoteTextCopy.Probe));
                if(CanControl && CanClipboard)
                {
                    wire.Send(Kind.Ping,BitConverter.GetBytes(RemoteTextCopy.PasteProbe));
                    wire.Send(Kind.Ping,BitConverter.GetBytes(RemoteTextCopy.ScopeProbe));
                }
                if(CanControl && CanClipboard && CanFiles && CopiedFilesReceived!=null) wire.Send(Kind.Ping,BitConverter.GetBytes(ClipboardFileOffer.Probe));
                if(CursorChanged!=null && sessionMode!=SessionMode.Files && sessionMode!=SessionMode.Wall) wire.Send(Kind.Ping,BitConverter.GetBytes(CursorState.Probe));
                if (CanFiles) wire.Send(Kind.Ping, BitConverter.GetBytes(SessionFilePermission.CapabilityProbe));
                long nextPing = 0;
                while (!closed)
                {
                    long now = clock.ElapsedMilliseconds;
                    if (now >= nextPing) { wire.Send(Kind.Ping, BitConverter.GetBytes(now)); nextPing = now + 1100; }
                    Packet next = null;
                    lock (gate)
                    {
                        if (closed) return;
                        if (outgoing.Count == 0) Monitor.Wait(gate, (int)Math.Max(1, nextPing - clock.ElapsedMilliseconds));
                        if (outgoing.Count > 0) { next = outgoing.First.Value; outgoing.RemoveFirst(); }
                    }
                    if (next != null) wire.Send(next.Type, next.Data);
                }
            }
            catch (Exception) { Dispose(); }
        }
        public void Dispose()
        {
            lock (gate)
            {
                if (closed) return;
                if(pendingWrite!=null) { pendingWrite.TrySetResult(false); pendingWrite=null; }
                closed = true; outgoing.Clear(); Monitor.PulseAll(gate);
            }
            if (client != null) client.Close();
            CloseSessionAudio();
            if (ssl != null) ssl.Dispose();
        }
    }
}
